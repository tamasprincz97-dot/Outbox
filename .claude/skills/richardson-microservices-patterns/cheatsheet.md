# Cheatsheet: Microservices Patterns (Richardson)

## Saga design: decision rules
| If… | Then… | Because |
|---|---|---|
| A command updates data in more than one service | Use a saga, not 2PC/XA | 2PC lowers availability (2 × 99.5% ≈ 99%), and brokers and NoSQL stores often lack XA |
| The saga has more than 2–3 steps, or ordered compensations | Orchestration | Choreography scatters the logic and risks cyclic dependencies |
| A step can fail for business reasons | Put it before the pivot, as a compensatable step | Only work before the pivot can be undone |
| A step can't be undone (charging a card, sending an email) | Make it the pivot, or a retriable step after the pivot | After the pivot the saga always completes |
| A step only reads, or is followed only by steps that always succeed | It needs no compensation | There is nothing to undo |
| A record is changed mid-saga | Set a `*_PENDING` semantic lock and pick a policy: fail and retry, or block | Prevents dirty reads; blocking needs deadlock detection |
| Balances or counters are updated | Use commutative updates (debit/credit) | A compensation can't clobber other sagas' changes |
| A risky "release" update (e.g. increasing credit) | Do it last, in a retriable step (pessimistic view) | It is never compensated, so no dirty reads |
| The final step overwrites a record | Reread value or version first | Prevents lost updates |
| Cancel can arrive before create | Version file or tombstone | Resolves requests that arrive out of order |
| The request is high-risk (large amounts of money) | Decide by value: saga or distributed transaction | Match the mechanism to the business risk |

## Messaging defaults
- Update the DB and publish in one transaction through the **outbox**. Use a **polling publisher** for an RDBMS at low scale, **log tailing** at scale or with NoSQL.
- Delivery is at-least-once: use an idempotent handler, or a PROCESSED_MESSAGES insert in the same transaction.
- For per-aggregate ordering, use **sharded channels** keyed by aggregate id.
- Every synchronous call needs a timeout, a cap on outstanding requests, a circuit breaker and a fallback (error, cached value, or omit).
- Availability of a synchronous chain is the product of its parts: 3 services at 99.5% give 98.5%, and 5 give about 97.5%.

## Smells (and where to look)
- Services that must deploy together: a **distributed monolith** (ch01).
- An `Order` class referenced everywhere: a **god class**; split it per bounded context (ch02).
- One transaction updating two aggregates: it should be a saga or a domain event (ch05).
- Polling an event store with `event_id > last`: use a PUBLISHED flag instead (ch06).
- A UI reading straight after a saga-starting POST: replication lag, so show a pending state (ch07).
- Many end-to-end tests: replace them with contract and component tests (ch09–ch10).
- Saga orchestrators running on Lambda: long-running consumers belong in containers (ch12).
- The monolith implementing compensations: reorder extraction so its step is the pivot or retriable (ch13).

## Thresholds and defaults
- Teams of 8–12 people, each owning one or more services.
- API versions: an additive change is MINOR; a breaking change is MAJOR, with both versions served side by side.
- Test pyramid: unit ≫ integration/contract > component ≫ end-to-end. Saga tests: the happy path plus one test per compensation path.
- Deployment preference: serverless, then container, then VM, then language package.
- Readiness probes check dependencies; liveness probes check only that the process is healthy.
- Migration: the "Law of Holes" says stop digging, so new features go into services. Extract the capability that gives the most benefit next.
