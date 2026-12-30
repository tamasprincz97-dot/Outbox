# Chapter 4: Managing Transactions with Sagas

## Core Idea
With a database per service, a command that updates several services cannot use ACID or XA/2PC distributed transactions; instead implement it as a **Saga** — a sequence of local transactions coordinated by asynchronous messaging, rolled back by explicit compensating transactions. Sagas are **ACD, not ACID**: they lack isolation, so you must design **countermeasures** (semantic lock, commutative updates, pessimistic view, reread value, version file, by value). Prefer orchestration (a state-machine orchestrator) for all but the simplest sagas.

## Frameworks Introduced
- **Saga (p. 114)**: maintain data consistency across services using a sequence of local transactions coordinated with asynchronous messaging. Define one saga per system command that updates data in multiple services.
  - When to use: any operation that writes to more than one service's database.
  - How: (1) the system operation runs the first local transaction; (2) completion of each local transaction (an event or reply message) triggers the next; (3) on a business-rule failure at step n+1, run compensations Cn…C1 in reverse order; (4) every step updates its DB and sends its message atomically via transactional messaging (Ch 3); (5) messages carry a correlation id (e.g., orderId).
  - Why it works: the broker buffers messages, so the saga completes even if a participant is temporarily down; participants stay loosely coupled.
  - Failure mode: concurrent sagas see each other's committed intermediate state -> anomalies.
- **Why not distributed transactions (XA / 2PC)**: many modern technologies don't support them (MongoDB, Cassandra, RabbitMQ, Kafka); they are synchronous IPC, so availability = product of all participants (two 99.5% services -> ~99%); CAP — architects now prefer availability over consistency.
- **Compensating transactions**: for forward step Ti, Ci semantically undoes it (Ci is a new committed transaction, not a rollback). Sequence on failure: T1…Tn, Cn…C1. Not needed for read-only steps (verifyConsumerDetails) or steps followed only by steps that always succeed (authorizeCreditCard).
- **Saga structure (Frank & Zahle model)**:
  - **Compensatable transactions** — can be rolled back by a compensating transaction; precede the pivot.
  - **Pivot transaction** — the go/no-go point; if it commits the saga runs to completion. It is either neither compensatable nor retriable, the last compensatable, or the first retriable transaction.
  - **Retriable transactions** — follow the pivot; guaranteed to succeed (retry until they do).
- **Choreography-based saga**: no central coordinator; participants subscribe to each other's domain events and react.
  - When to use: simple sagas with few participants.
  - How: each participant updates its DB and publishes an event atomically (transactional outbox); events include a correlation id so receivers map them to their own data.
- **Orchestration-based saga**: an orchestrator class whose sole responsibility is telling participants what to do, via command / async reply messaging.
  - When to use: recommended for all but the simplest sagas.
  - How: (1) model the orchestrator as a **state machine** (states = waiting for a reply; transitions triggered by participant replies; actions = send next command); (2) persist the orchestrator state (e.g., SAGA_INSTANCE table) together with sending the command; (3) treat the orchestrator's own service as just another participant (send it commands too); (4) keep the orchestrator to sequencing only — no business logic.
- **Countermeasures for lack of isolation (Frank & Zahle, 1998)** — detailed below.

## Key Concepts
- **ACD**: Atomicity (all steps execute or all are undone), Consistency (local referential integrity by DBs, cross-service by services), Durability (local DBs). Isolation is missing.
- **Anomaly**: concurrent execution yields a different outcome than serial execution. Three kinds: **lost update**, **dirty read**, **fuzzy/nonrepeatable read** (first two most common and hardest).
- **Semantic lock**: application-level flag (`*_PENDING` state) marking a record as being changed by an in-flight saga.
- **Correlation id**: data in each message (orderId) that lets participants find their own records.
- **Saga participant proxy**: class defining a participant's messaging API — command channel, command types, reply types — with statically typed endpoints.
- **Saga instance state**: persistent per-saga data (orderId, orderDetails, ticketId) that also builds the command messages.
- **SagaManager** (Eventuate Tram Saga): persists sagas, sends their commands, subscribes to replies, invokes the saga to handle them, and runs compensations in reverse order on failure.

## Mental Models
- Think of a saga as **ACD + countermeasures**; real monoliths already run below serializable isolation and many business processes (inter-bank transfers, Starbucks) are eventually consistent.
- Use the **compensatable -> pivot -> retriable** shape to place steps: put steps that can fail (validation, authorization) before or at the pivot; put steps that must not fail after it. Make the pivot the riskiest irreversible action (card authorization).
- Use a **state machine** to enumerate *all* scenarios — a sequence diagram shows only one path (Create Order has four: happy path plus failure at Consumer, Kitchen, or Accounting).
- Think of the orchestrator as a **traffic controller, not a brain**: smart orchestrator + dumb services is the failure mode.
- When reasoning about isolation, ask per record: "Who else can read or write this between my first and last step, and what is the business risk?" Pick the countermeasure by that risk.

## Countermeasures in Detail
| Countermeasure | Prevents | How | Trade-off / notes |
|---|---|---|---|
| **Semantic lock** | Lost updates, dirty reads | A compensatable transaction sets a flag (e.g., `Order.state = APPROVAL_PENDING`, `REVISION_PENDING`); a retriable transaction clears it on success (APPROVED) or a compensating one on rollback (REJECTED). | You must also decide how other sagas treat a locked record: (a) **fail** and tell the client to retry later — simple, but client needs retry logic; (b) **block** until released — effectively re-creates ACID isolation, serializes sagas, removes retry burden, but you must manage locks and implement **deadlock detection** that rolls back and re-executes a saga. |
| **Commutative updates** | Lost updates | Design updates to be executable in any order (Account `debit()`/`credit()`, ignoring overdraft). Compensation = the inverse operation. | Only works where the domain operation is naturally commutative. |
| **Pessimistic view** | Dirty reads (business risk) | Reorder saga steps so risky increases happen last in a **retriable** transaction. Cancel Order: cancel order -> cancel delivery -> *then* increase available credit. | Reduces rather than eliminates risk; reorders business flow. |
| **Reread value** | Lost updates | Before overwriting, reread the record and verify it is unchanged; if changed, abort (and maybe restart) the saga, triggering compensations. A form of **Optimistic Offline Lock**. | E.g., approveOrder() checks the Order wasn't cancelled since creation. Use a version column. |
| **Version file** | Out-of-order operations | Record operations as they arrive and execute them in the correct order — turns noncommutative ops into commutative. Accounting Service records `Cancel Authorization`; when `Authorize Card` arrives later, it skips authorizing. | Needs a per-record operation log; participant gets more complex. |
| **By value** | Business risk overall | Use each request's properties to choose the mechanism: low-risk -> saga (+countermeasures); high-risk (large amounts of money) -> distributed transaction. | Dynamic trade-off among business risk, availability, scalability. |

**Anomaly scenarios to remember**
- *Lost update*: Create Order Saga creates Order -> Cancel Order Saga cancels it -> Create Order Saga's last step approves it -> a cancelled order ships. Fix: semantic lock or reread value.
- *Dirty read*: with consumer credit limits, Cancel Order Saga increases credit -> Create Order Saga reduces credit -> Cancel Order Saga is rolled back (too late to cancel delivery) and compensates by reducing credit -> the consumer exceeded the limit. Fix: pessimistic view (increase credit last, in a retriable step).

## Saga Participant Design
- Participants expose a **command channel** (e.g., `kitchenService`) and handle each command in a **local transaction** that updates their aggregate and sends a **reply** (success/failure) atomically.
- Each forward command that a compensation might undo gets a matching **compensating command** on the same channel (CreateTicket / CancelCreateTicket; createOrder / rejectOrder).
- Model intermediate participant states explicitly (Ticket `CREATE_PENDING` -> `AWAITING_ACCEPTANCE` or `CREATE_REJECTED`) — these are semantic locks on the participant side.
- Replies must carry enough data for the orchestrator to continue (CreateTicketReply returns `ticketId`, stored in saga state).
- Handlers must be **idempotent / deduplicated** (at-least-once delivery, Ch 3) and use **transactional messaging**.
- A service may be both orchestrator and participant: Order Service orchestrates CreateOrderSaga *and* handles `ApproveOrderCommand` / `RejectOrderCommand` via `OrderCommandHandlers`.
- With orchestration, participants need no knowledge of other participants' events, and domain objects stay simple: Order goes straight from APPROVAL_PENDING to APPROVED with no per-step states.
- Migration tip (Ch 13): it is much simpler if a legacy monolith participating in sagas only executes **retriable** transactions.

## Anti-patterns
- **XA/2PC across services**: unsupported by modern stores/brokers, kills availability.
- **Updating the DB and publishing the event non-atomically**: lost steps; always use the outbox.
- **Choreography for complex sagas**: logic smeared across services, hard to understand; cyclic dependencies (Order -> Accounting -> Order) are a design smell; risk that Accounting must change in lockstep with Order's lifecycle.
- **Smart orchestrator, dumb services**: orchestration with business logic inside the orchestrator.
- **Ignoring isolation**: assuming sagas behave like serializable transactions leads to shipping cancelled orders or exceeding credit limits.
- **Compensations for steps after the pivot**: retriable steps must simply be retried until they succeed.

## Code Examples
Orchestrator definition using the Eventuate Tram Saga DSL (Listing 4.2, Java):
```java
public class CreateOrderSaga implements SimpleSaga<CreateOrderSagaState> {
  private SagaDefinition<CreateOrderSagaState> sagaDefinition;
  public CreateOrderSaga(OrderServiceProxy orderService,
                         ConsumerServiceProxy consumerService,
                         KitchenServiceProxy kitchenService,
                         AccountingServiceProxy accountingService) {
    this.sagaDefinition =
       step()
         .withCompensation(orderService.reject,
                           CreateOrderSagaState::makeRejectOrderCommand)
       .step()
         .invokeParticipant(consumerService.validateOrder,
                CreateOrderSagaState::makeValidateOrderByConsumerCommand)
       .step()
         .invokeParticipant(kitchenService.create,
                CreateOrderSagaState::makeCreateTicketCommand)
         .onReply(CreateTicketReply.class,
                CreateOrderSagaState::handleCreateTicketReply)
         .withCompensation(kitchenService.cancel,
                CreateOrderSagaState::makeCancelCreateTicketCommand)
       .step()
         .invokeParticipant(accountingService.authorize,
                CreateOrderSagaState::makeAuthorizeCommand)
       .step()
         .invokeParticipant(kitchenService.confirmCreate,
                CreateOrderSagaState::makeConfirmCreateTicketCommand)
       .step()
         .invokeParticipant(orderService.approve,
                CreateOrderSagaState::makeApproveOrderCommand)
       .build();
  }
}
```
- **What it demonstrates**: each step = forward command (`invokeParticipant`), optional reply handler (`onReply`, stores ticketId in saga state), optional compensation (`withCompensation`). Step 1 has only a compensation (the Order is created locally before the saga starts). Steps after `authorize` (the pivot) have no compensations — they are retriable.

## Reference Tables
**Create Order Saga steps and transaction types (Table 4.1 + Figure 4.8)**

| Step | Service | Transaction | Compensation | Type |
|---|---|---|---|---|
| 1 | Order Service | createOrder() (APPROVAL_PENDING) | rejectOrder() | Compensatable |
| 2 | Consumer Service | verifyConsumerDetails() | — (read-only) | Compensatable |
| 3 | Kitchen Service | createTicket() (CREATE_PENDING) | rejectTicket() | Compensatable |
| 4 | Accounting Service | authorizeCreditCard() | — | **Pivot** |
| 5 | Kitchen Service | approveTicket() (AWAITING_ACCEPTANCE) | — | Retriable |
| 6 | Order Service | approveOrder() (APPROVED) | — | Retriable |

**Choreography vs Orchestration**

| | Choreography | Orchestration |
|---|---|---|
| Coordination | Participants exchange events (pub/sub) | Orchestrator sends commands, receives async replies |
| Benefits | Simplicity (publish events on create/update/delete); loose coupling (participants don't know each other) | Simpler dependencies (no cycles: orchestrator -> participants only); less coupling (participants just expose an API, don't track others' events); separation of concerns, simpler domain objects (no saga-step states) |
| Drawbacks | Harder to understand (no single definition); cyclic dependencies; risk of tight coupling (subscriber must track every relevant event) | Risk of centralizing too much business logic in the orchestrator |
| Use for | Simple sagas | Everything else (author's default) |

**Orchestrator state machine (Figure 4.7)**

| State | On reply | Next state / action |
|---|---|---|
| (start) | — | send VerifyConsumer -> Verifying Consumer |
| Verifying Consumer | ConsumerVerified | send CreateTicket -> Creating Ticket |
| Verifying Consumer | ConsumerVerificationFailed | send RejectOrder -> Rejecting Order |
| Creating Ticket | TicketCreated | send AuthorizeCard -> Authorizing Card |
| Creating Ticket | TicketCreationFailed | send RejectOrder -> Rejecting Order |
| Authorizing Card | CardAuthorized | send ApproveTicket -> Approving Ticket |
| Authorizing Card | CardAuthorizationFailed | send RejectTicket -> Rejecting Ticket (then RejectOrder) |
| Approving Ticket | TicketApproved | send ApproveOrder -> Approving Order |
| Approving Order | OrderApproved | **Order Approved** (final) |
| Rejecting Order | OrderRejected | **Order Rejected** (final) |

## Worked Example
**Create Order Saga, both styles, plus failure.**

*Choreography — happy path (events on per-aggregate channels):*
1. Order Service creates Order (APPROVAL_PENDING), publishes **OrderCreated**.
2. Consumer Service consumes OrderCreated, verifies consumer, publishes **ConsumerVerified**.
3. Kitchen Service consumes OrderCreated, validates, creates Ticket (CREATE_PENDING), publishes **TicketCreated**.
4. Accounting Service consumes OrderCreated, creates a CreditCardAuthorization (PENDING).
5. Accounting consumes TicketCreated + ConsumerVerified, charges the card, publishes **CreditCardAuthorized**.
6. Kitchen consumes it -> Ticket AWAITING_ACCEPTANCE.
7. Order Service consumes it -> Order APPROVED, publishes **OrderApproved**.
*Failure*: at step 5 Accounting publishes **CreditCardAuthorizationFailed**; Kitchen -> Ticket REJECTED; Order Service -> Order REJECTED. Every event carries orderId as correlation id.

*Orchestration — happy path*: OrderService.createOrder() (in one local transaction) creates the Order, publishes domain events, and calls `SagaManager.create(new CreateOrderSagaState(orderId, details))`, which runs step 1, sends **VerifyConsumer** to the Consumer Service channel, and saves the saga instance. Then: ConsumerVerified -> **CreateTicket** -> TicketCreated (saga state stores ticketId) -> **AuthorizeCard** -> CardAuthorized -> **ApproveTicket** -> **ApproveOrder** (sent to Order Service's own `orderService` channel, handled by `OrderCommandHandlers.approveOrder`, which returns `withSuccess()`). On each reply the SagaManager loads the saga instance, executes the next step, sends the command, and saves the instance.

*Orchestration — card authorization fails*: T1 createOrder (APPROVAL_PENDING), T2 verifyConsumer, T3 createTicket (CREATE_PENDING), T4 authorize **fails** -> C3 Ticket CREATE_REJECTED -> C1 Order REJECTED.

*Concurrency*: while the Order is APPROVAL_PENDING, a `cancelOrder()` request hits the semantic lock — either fail with "try again later" or block until the Create Order Saga finishes.

## Key Takeaways
1. One saga per multi-service command; each step is a local ACID transaction plus an atomically published message.
2. Write explicit compensating transactions for every compensatable step; run them in reverse order.
3. Structure sagas as compensatable steps -> pivot -> retriable steps; retriable steps never compensate, they retry.
4. Default to orchestration modeled as a persisted state machine; keep orchestrators free of business logic; use choreography only for simple flows.
5. Sagas are ACD — design countermeasures from day one; `*_PENDING` semantic locks are the workhorse, plus reread value (optimistic versioning), commutative updates, pessimistic view, version file, by value.
6. Decide per operation how to treat semantically locked records (fail-and-retry vs block-with-deadlock-detection).
7. Use typed participant proxies for compile-time-safe command endpoints and narrow, testable contracts.
8. Clients of saga-backed operations get eventual outcomes: return the id immediately, then poll or notify.

## Connects To
- **Ch 3**: Transactional outbox, idempotent handlers, async request/response with correlation ids — the plumbing every saga step relies on.
- **Ch 5**: Order and Ticket aggregates with `*_PENDING` state machines; domain events that drive choreography.
- **Ch 6**: sagas with event sourcing (orchestrators and participants as event-sourced aggregates).
- **Ch 7**: CQRS views must tolerate sagas' intermediate states.
- **Ch 10**: testing sagas and participant proxies (consumer-driven contract tests).
- **Ch 13**: monolith as a saga participant (retriable-only).
- **.NET mapping** (not from the book): MassTransit state-machine sagas / NServiceBus sagas play the role of Eventuate Tram Saga's SagaManager + SagaDefinition; EF Core outbox features implement the transactional outbox; a `RowVersion` concurrency token implements reread value.
- **Frank & Zahle (1998)** "Semantic ACID properties in multidatabases..." — source of the countermeasures. (External, not cited in this chapter: Garcia-Molina & Salem, "Sagas", 1987.)
