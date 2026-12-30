# Chapter 9: Testing microservices: Part 1

## Core Idea
Microservices only pay off with automated tests, and the hard part shifts from testing each service to testing the *interactions* between services. Follow the test pyramid: many fast unit tests, including **sociable unit tests for sagas**; **Consumer-driven contract tests** (p. 302) and **Consumer-side contract tests** (p. 303) in place of most end-to-end tests; and a per-service deployment pipeline that runs the fast suites first.

## Frameworks Introduced
- **Four-phase test** (xUnit Patterns): **Setup** (initialize the fixture: the SUT and its dependencies) → **Exercise** (invoke the SUT) → **Verify** (assert on the result and state) → **Teardown** (often omitted; e.g., roll back a database transaction).
- **Test quadrant** (Brian Marick): business- vs technology-facing × support programming vs critique the application.
  - Q1 (automated, tech-facing, supports programming): unit and integration tests. Q2 (automated, business-facing, supports programming): component and end-to-end tests. Q3 (manual, business-facing critique): usability, exploratory. Q4 (manual or automated, tech-facing critique): nonfunctional acceptance tests such as performance.
- **Test pyramid** (Mike Cohn / Fowler): unit at the base → integration → component → end-to-end at the top. Write fewer tests as you move up, because scope brings slowness, complexity and flakiness, and "unreliable tests are almost as bad as no tests."
- **Consumer-driven contract test** (p. 302): an integration test *of the provider* that checks its API has the "shape" the consumer expects.
  - When to use: every service-to-service interaction: REST client → service, domain event consumer → publisher, command requestor → replier.
  - How: (1) the consumer team writes **contracts**: example request/response pairs, or example messages; (2) they hand them to the provider by pull request; (3) the provider's pipeline runs tests generated from the contracts; (4) the provider publishes the contracts (e.g., a JAR in Maven); (5) the consumer uses the published contracts to configure stubs for its own tests. A failing contract test tells the provider it made a breaking change: fix it or talk to the consumer.
  - For REST, a contract checks method + path, headers, request body, and response status/headers/body. It does **not** test business logic.
  - Messaging: a *domain event contract* = one example event (provider test makes the provider emit it; consumer test checks it can handle it). An *async request/response contract* = request message + reply message (consumer test uses a stub subscriber that replies).
- **Consumer-side contract test** (p. 303): verifies that the client of a service can talk to it, using the same contract to drive an HTTP or messaging stub.
- **Deployment pipeline** (Jez Humble): pre-commit tests (unit, on the developer's machine) → commit stage (compile, unit tests, static analysis) → integration tests stage → component tests stage → deploy. Fast feedback first; environments get more production-like as code moves along.
- **Unit test strategy per class** (hexagonal architecture, Fig 9.11):
  - **Sociable** (class + real dependencies): entities, value objects, **sagas**.
  - **Solitary** (mock dependencies): domain services, controllers, inbound/outbound messaging adapters.

## Key Concepts
- **System Under Test (SUT)**: whatever is being tested, from a class up to the whole application.
- **Test double**: replaces a dependency. A **stub** returns values to the SUT; a **mock** lets the test verify the SUT called the dependency correctly (a mock is often also a stub).
- **Unit / integration / component / end-to-end tests**: respectively a class; a service's interaction with infrastructure or other services; acceptance tests for one service; acceptance tests for the whole application.
- **Compile-time tests**: tests run as part of the edit-run loop. They must finish in seconds.
- **Solitary vs sociable unit test**: isolated with mocks vs exercised together with its real collaborators.
- **Testing by example**: contracts are concrete example messages rather than schemas (OpenAPI/JSON Schema), because tests need example requests and example responses for stubs anyway.
- **Mock MVC tests**: controller tests through a mock HTTP layer (Spring Mock Mvc, Rest Assured Mock MVC) that exercise routing and JSON mapping without the network. Equivalent in ASP.NET Core: `WebApplicationFactory`/`TestServer`.

## Mental Models
- Think of every arrow between services as a contract. Test the contract on both sides in isolation instead of starting both services.
- Use the pyramid as a budget: push each assertion down to the smallest scope that can catch the bug.
- Treat a saga as business logic, not plumbing: unit test it as thoroughly as an entity.
- Write a failing test that reproduces a bug before fixing it, even if you don't practice TDD.

## Anti-patterns
- **Throwing code over the wall to QA / manual testing**: slow, too late in delivery. Per the Sauce Labs 2018 report, only 26% of organizations were mostly automated and 3% fully automated.
- **Verifying inter-service compatibility with end-to-end tests**: slow, brittle, drags in transitive dependencies. Use contract tests.
- **Saga tests with a real database and broker plus participant stubs**: they work but are slow. Mock the database and messaging so the test covers the saga's own responsibility.
- **Testing a controller by calling its methods directly**: misses request routing and serialization.
- **Schema-only contracts**: still need example requests and responses to drive tests.

## Code Examples
Saga unit test with the Eventuate Tram Saga testing DSL (Listing 9.4, compensation path; indentation restored after the PDF conversion lost it):
```java
@Test
public void shouldRejectOrderDueToConsumerVerificationFailed() {
  given()
    .saga(new CreateOrderSaga(kitchenServiceProxy),
          new CreateOrderSagaState(ORDER_ID, CHICKEN_VINDALOO_ORDER_DETAILS)).
  expect().
    command(new ValidateOrderByConsumer(CONSUMER_ID, ORDER_ID,
                                        CHICKEN_VINDALOO_ORDER_TOTAL)).
    to(ConsumerServiceChannels.consumerServiceChannel).
  andGiven().
    failureReply().                                   // participant says no
  expect().
    command(new RejectOrderCommand(ORDER_ID)).        // compensating command
    to(OrderServiceChannels.orderServiceChannel);
}
```
- **What it demonstrates**: a saga test is a script of *expected command → simulated reply → next expected command*, with the database and broker mocked under the DSL. Write one test for the happy path and one for each step that can fail and trigger compensation.

## Reference Tables
**Which unit test style for which class**

| Class (hexagonal role) | Example | Test style | Tooling in book |
|---|---|---|---|
| Entity | `Order` | Sociable | JUnit |
| Value object | `Money` | Sociable (effectively solitary: no app dependencies) | JUnit |
| Saga | `CreateOrderSaga` | Sociable, infrastructure mocked | Eventuate Tram Saga test DSL |
| Domain service | `OrderService` | Solitary (mock repositories, publisher, saga managers) | Mockito |
| Controller | `OrderController` | Solitary via mock MVC | Rest Assured Mock MVC |
| Event/message handler | `OrderEventConsumer` | Solitary with stubbed messaging | Eventuate Tram Mock Messaging |

**Interaction type → contract contents**

| Interaction | Contract | Provider test | Consumer test |
|---|---|---|---|
| REST request/response | Example HTTP request + response | Generated test sends the request, compares the response | HTTP stub server returns the response |
| Publish/subscribe | Example domain event | Trigger the provider, check the emitted event matches | Feed the event to the handler |
| Async request/response | Command message + reply message | Send the command, check the reply | Stub subscriber replies to the command |

## Worked Example
**Unit testing FTGO Order Service's saga-related code**

1. *Entity* — `OrderTest`: `setUp()` calls `Order.createOrder(CONSUMER_ID, AJANTA_ID, CHICKEN_VINDALOO_LINE_ITEMS)`; `shouldCalculateTotal()` asserts `getOrderTotal() == price × quantity`.
2. *Saga, happy path* — `CreateOrderSagaTest.shouldCreateOrder()`: given a `CreateOrderSaga` plus `CreateOrderSagaState(ORDER_ID, details)`, expect `ValidateOrderByConsumer` on the `consumerService` channel → send `successReply()` → expect `CreateTicket(AJANTA_ID, ORDER_ID, null)` on the `kitchenService` channel. Continue similarly through card authorization and ticket/order approval.
3. *Saga, compensation* — Consumer Service replies with a failure → expect `RejectOrderCommand(ORDER_ID)` to Order Service. Add one test per failure point (e.g., card authorization fails after the ticket is created → expect `RejectTicket` then `RejectOrder`).
4. *Domain service* — `OrderServiceTest.shouldCreateOrder()`: mock `OrderRepository`, `DomainEventPublisher`, `RestaurantRepository` and the three `SagaManager`s (create/cancel/revise). Stub `restaurantRepository.findById` and `orderRepository.save` (which assigns the ID). Call `createOrder(...)`, then verify (a) the order was saved, (b) `OrderCreatedEvent` was published, (c) `createOrderSagaManager.create(new CreateOrderSagaState(ORDER_ID, details), Order.class, ORDER_ID)` was called.
5. *Controller* — `OrderControllerTest`: stub `orderRepository.findById(1L)`, `GET /orders/1`, assert status 200 and the JSON `orderId`, `state`, `orderTotal`.
6. *Event handler* — `OrderEventConsumerTest`: publish a `RestaurantCreated` event from aggregate `Restaurant`/`AJANTA_ID`, verify `orderService.createMenu(AJANTA_ID, menu)`.
7. *Still unverified*: MySQL persistence, whether saga commands use the right format and channel, and whether `RestaurantCreated` matches what Restaurant Service actually publishes. Integration and contract tests cover these (Ch 10).

## Saga Relevance (C#/.NET mapping)
- The book's split maps cleanly. Test the orchestrator's *state machine* as a sociable unit test: feed replies, assert the next command or compensation. MassTransit's `InMemoryTestHarness`/`ITestHarness` with `ISagaStateMachineTestHarness` does this in-memory. A plain hand-rolled orchestrator can be tested with a fake `ICommandSender` that records outgoing commands.
- Test the service that *starts* a saga solitarily: verify it persists the aggregate in `APPROVAL_PENDING`, publishes `OrderCreated`, and creates or starts the saga with the right state (mock `ISagaManager`/`IPublishEndpoint`).
- Cover every compensation path, not only the happy path. Each pivot or failure point in the saga definition (Ch 4) deserves a test.
- Command/reply interactions between the orchestrator and participants are contracts. Write async request/response contract tests for them (Ch 10).

## Key Takeaways
1. Automate tests: it is the only route to short lead times and it forces a testable design.
2. Most tests should be fast unit tests; keep end-to-end tests to a minimum.
3. Unit test sagas as sociable tests with infrastructure mocked: the happy path plus every rollback path.
4. Domain services, controllers and message adapters get solitary tests with mocks; controllers go through a mock HTTP layer.
5. Replace "start both services" tests with consumer-driven contracts run in the provider's pipeline, reusing the same contracts as consumer-side stubs.
6. Each service gets its own deployment pipeline ordered from fastest to slowest feedback.

## Connects To
- **Ch 4**: sagas (`CreateOrderSaga`, compensating transactions) are what's being tested.
- **Ch 5**: entities, value objects, domain services, hexagonal architecture.
- **Ch 10**: integration, contract (Spring Cloud Contract details), component and end-to-end tests.
- **Ch 3**: interaction styles that define the contract types.
- **Continuous Delivery (Humble & Farley)**; **xUnit Test Patterns (Meszaros)**; **Pact** as the polyglot contract-testing alternative (PactNet for .NET).
