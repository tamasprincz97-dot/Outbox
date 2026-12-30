# Chapter 29: Testing
*Understanding Distributed Systems, 2nd ed., pages 295–305*

## Core Idea
Most software cost is maintenance, and good tests are the minimum requirement for changing a system without breaking it. Write the smallest test (by scope and by size) that verifies a behavior, prefer real implementations or fakes over mocks, escalate to end-to-end tests where the risk of silent breakage is high, and use formal specification (TLA+) to catch design bugs before code exists.

## Frameworks and Mechanisms
**Part V framing (maintainability).** The majority of software cost comes after initial development: fixing bugs, adding features, operating. Developers now test and operate what they write, which needs an end-to-end view of the lifecycle: tests to change safely (Ch 29), safe automated release (Ch 30), monitoring (Ch 31), debugging with observability (Ch 32), and changing behavior without code changes (Ch 33).

**Why test.** The later a bug is found, the more it costs. The real payoff comes when changing existing code (fixes, refactorings, features) without breaking expected behaviors; tests are also always up-to-date documentation and improve public interfaces. Limits: tests only cover failures developers can imagine, not emergent production behavior. Rule: if you want to be confident the implementation behaves a certain way, add a test for it.

**Scope (what the system under test, SUT, is).**
- **Unit test**: a small part of the codebase such as a class (the sociable kind). Changes only when the SUT's behavior changes. It should use only public interfaces, test state changes (not predetermined sequences of actions), and test behaviors (how the SUT handles an input in a given state).
- **Integration test**: verifies a service interacts with an external dependency as expected. Narrow (Fowler): only the code paths talking to one dependency, such as an adapter. Broad: across multiple live services, here called end-to-end.
- **End-to-end test**: spans multiple services, e.g., a user-facing scenario; runs in shared environments (staging, production) and must not impact other tests or users. Slow, prone to intermittent failures, expensive to maintain, hard to localize on failure; but they catch unanticipated side effects and emergent behaviors.
- **User journey test**: frame end-to-end tests as multi-step journeys (create, modify, cancel an order); faster than separate tests for each part.
- **Test pyramid**: many unit tests, fewer integration tests, even fewer end-to-end tests. Flaky tests are nearly as bad as none: developers stop trusting and ignore them.

**Size (resources needed).** Correlated with scope but distinct.
- **Small**: single process, no blocking calls or I/O; fast, deterministic, rarely flaky.
- **Intermediate**: single node, local I/O (disk, localhost network); more non-determinism.
- **Large**: multiple nodes; even more non-determinism and delay.
- Write the smallest possible test for a behavior.

**Test doubles, in order of preference.**
1. The real implementation, when it is fast, deterministic and has few dependencies.
2. A **fake** (lightweight working implementation, e.g., in-memory database), ideally maintained by the dependency's developers.
3. A **stub** (always returns the same value) or **mock** (has expectations on how it is called, tests interactions): last resort; least resemblance, brittle tests.
- The weaker a double resembles the real thing, the less confidence its tests deserve.
- **Contract tests**: for integration tests, mock the dependency from a contract (request plus expected response, e.g., an HTTP request and response); the dependency's own suite replays the same contract to make sure the response stays valid.

**Choosing per dependency (practical example).** Endpoint talking to a data store, another team's internal service, and a third-party billing API: mock the internal service if the endpoint does not call it; use the data store's in-memory fake; use the billing provider's testing endpoint that issues fake transactions if no fake exists. When silent breakage is very costly, go bigger: GDPR user-data purge across the stack (fines up to 20 million euros or 4% annual turnover, whichever is greater) warrants a periodic end-to-end test in production against live services.

**Formal verification.** A specification (informal one-pager up to a machine-checkable model) helps reason about the design, documents it and guides implementation; a formal language adds **model checking**. Specify only the parts most likely to contain errors and hard to catch with tests, and choose the abstraction level (what to omit).
- **TLA+** (Temporal Logic of Actions): a behavior is a sequence of states; a state is an assignment of values to global variables; the specification is the set of all possible behaviors. Used by Amazon and Microsoft (S3, Cosmos DB).
- **Safety property**: true in every state of a behavior (invariant). **Liveness property**: something eventually happens.
- Value: a system at scale eventually reaches all states, and humans are bad at imagining several rare events coinciding. A failing check returns an error trace (the sequence of states violating the property).

## Key Concepts
- **SUT**: the code paths a test actually tests, which defines its scope.
- **Fake / stub / mock**: working lightweight implementation / fixed return value / object with call expectations.
- **Contract test**: a shared request/response definition used to mock a dependency and to verify the dependency.
- **User journey test**: an end-to-end test covering a multi-step user interaction.
- **Model checking**: algorithmic verification that a formal specification satisfies its properties.
- **Safety / liveness**: always true / eventually happens.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| GDPR fine | 20 million euros or 4% annual turnover | 302 |

## Worked Example
Migrating a service from key-value store X to cheaper, faster Y without downtime: (1) dual write to X and Y, read from X; (2) one-off batch backfill of Y with older data from X; (3) switch reads and writes to Y. A TLA+ model checker finds a liveness violation: an instance crashing after the first write but before the second leaves the stores inconsistent. Making the dual write atomic fixes that, but two instances writing concurrently can still apply writes in different orders to each store. Fix: put a message channel between the service and the data stores that serializes all writes into a single global order. Conclusion: a formal model tests architectural decisions that are hard to verify otherwise.

## Anti-patterns
- **Unit tests coupled to call sequences or internals**: break on refactoring instead of only on behavior change.
- **Flaky tests**: nearly as bad as no tests; developers ignore their failures.
- **Many end-to-end tests where smaller ones would do**: brittle, slow, costly.
- **Defaulting to mocks and stubs**: least resemblance to real behavior, brittle tests.
- **Dual writes to two stores as a migration strategy**: crashes between writes and concurrent write ordering diverge the stores.

## Key Takeaways
1. Write the smallest test, in scope and size, that proves the behavior; keep the pyramid shape.
2. Prefer real implementation, then a vendor-maintained fake, then stubs or mocks.
3. Pair mocks with contract tests for integration points.
4. Promote to a production end-to-end test with live services when silent failure is expensive.
5. Model the error-prone parts of a design (migrations, concurrent writes) in TLA+ and check safety and liveness before coding.

## Connects To
- **Ch 13**: transactions and using a message channel to serialize writes (section 13.1).
- **Ch 24**: incorrect error handling that simple tests would catch.
- **Ch 30**: small tests run on the PR; larger ones later in the pipeline; upgrade-downgrade tests.
- **Ch 31**: chaos testing validates resiliency mechanisms in production.
