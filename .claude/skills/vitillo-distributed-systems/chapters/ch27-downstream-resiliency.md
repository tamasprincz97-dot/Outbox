# Chapter 27: Downstream resiliency
*Understanding Distributed Systems, 2nd ed., pages 271–278*

## Core Idea
Tactical patterns that stop faults in downstream dependencies from propagating into the caller: timeouts detect connectivity faults, retries with capped exponential backoff and jitter absorb transient ones, and circuit breakers stop calls entirely for non-transient ones. Retries help when the next call is expected to succeed; circuit breakers when it is expected to fail.

## Frameworks and Mechanisms
**Timeout.** Fail a network call when no response arrives in time; calls without one may never return and leak resources (Ch 24). Timeouts are a must-have for any operation that can potentially never return, including acquiring a mutex.
- Defaults are often missing: XMLHttpRequest defaults to 0 (no timeout); fetch originally had no way to set one (later via the Abort API); Python requests defaults to infinity; Go's HTTP package uses none by default; .NET Core HttpClient defaults to 100 seconds (lax but better than none).
- Rule: always set timeouts on network calls; be wary of third-party libraries that make network calls without exposing timeout settings.
- **Choosing the value from a false timeout rate**: decide what fraction of calls that would eventually succeed you accept timing out, then set the timeout at the matching percentile. 0.1% false timeouts means timeout at the 99.9th percentile of the downstream response time.
- Measure the whole lifecycle of every call at integration points: duration, status code, whether a timeout fired.
- Wrap network calls in a library function that sets the timeout and monitors, or use a co-located reverse proxy (sidecar / service mesh) that enforces timeouts and monitors calls.

**Retry.** After a failure or timeout, either fail fast or retry. Retrying after a backoff likely succeeds for short-lived connectivity issues; retrying immediately against an overwhelmed service makes it worse. Slow retries down with growing delays until a maximum retry count or a total elapsed time is reached.
- **Capped exponential backoff**: `delay = min(cap, initial-backoff * 2^attempt)`.
- **Jitter**: clients that failed together retry together and hit the degraded service with load spikes (retry storm, herding). Randomise: `delay = random(0, min(cap, initial-backoff * 2^attempt))`.
- **Retry queue**: for batch applications without real-time requirements, park the failed request in a queue and let the same or another process retry it later.
- **Do not retry non-transient errors**: e.g., not authorized; fail fast and cancel. Understand the consequences of retrying a call that is not idempotent.
- **Retry amplification**: client -> A -> B -> C. If B retries C, A sees a longer execution and is more likely to time out and retry, so the client does too. Retries at multiple levels multiply; the deeper the service, the more load it sees. With long dependency chains, retry at a single level and fail fast at all others.

**Circuit breaker.** Detects long-term degradation of a dependency and stops sending requests, so a sub-system can fail without slowing down the caller ("the fastest network call is the one we don't have to make"). State machine:
- **Closed**: pass-through; counts failures (errors, timeouts). Above a threshold within a time interval it trips to open.
- **Open**: calls fail immediately without being attempted. Plan the business behaviour: for non-critical dependencies degrade gracefully (Amazon's front page renders without recommendations).
- **Half-open**: after some time, the next call passes through; success -> closed, failure -> open.
- The failure threshold and the open-to-half-open wait depend on context; set them from data about past failures.

## Key Concepts
- **False timeout rate**: fraction of calls that would have returned a response but are timed out.
- **Capped exponential backoff**: retry delay doubling per attempt up to a cap.
- **Jitter**: random spread of retry delays to avoid synchronized retries.
- **Retry storm**: synchronized retries producing load spikes on a degraded service.
- **Retry amplification**: multiplication of retries across levels of a call chain.
- **Circuit breaker**: closed/open/half-open state machine that blocks calls to a failing dependency.
- **Graceful degradation**: continue with reduced functionality when a non-critical dependency is down.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| XMLHttpRequest example timeout | 10000 | 272 |
| XMLHttpRequest default timeout | zero | 272 |
| .NET Core HttpClient default timeout | 100 seconds | 272 |
| Example accepted false timeout rate | 0.1% | 273 |
| Matching timeout percentile | 99.9th percentile | 273 |
| Backoff formula (min of cap and initial backoff times 2^attempt) | cap, initial-backoff | 274 |
| Example cap | 8 seconds | 274 |
| Example initial backoff | 2 seconds | 274 |

## Worked Example
Capped exponential backoff with initial backoff 2 seconds and cap 8 seconds: first retry waits 2 s, second 4 s, third 8 s, every further retry 8 s. Without jitter, all clients that failed at the same moment retry on the same schedule and produce synchronized spikes; with `random(0, ...)` the same schedule becomes an upper bound and the load is smoothed.

## Anti-patterns
- **Relying on library defaults for timeouts**: many are zero, infinite or lax.
- **Retrying immediately or in lockstep**: worsens an overwhelmed service; use backoff with jitter.
- **Retrying every error**: non-transient errors (authorization) will fail again.
- **Retrying non-idempotent calls blindly**: side effects can break correctness.
- **Retrying at every level of a deep chain**: amplifies load on the deepest services.
- **Keeping retrying a dependency that stays down**: slows the caller and spreads the slowness; open a circuit.

## Key Takeaways
1. Every network call gets a timeout; derive it from an accepted false timeout rate and the matching percentile.
2. Centralise timeouts and call metrics in a client wrapper or sidecar.
3. Retry with capped exponential backoff and jitter, bounded by count or total time.
4. Retry at one level of a call chain; fail fast elsewhere.
5. Use a circuit breaker for non-transient failures, and define the degraded behaviour for an open circuit.
6. Tune breaker thresholds and timers from historical failure data.

## Connects To
- **Ch 5**: idempotency and the consequences of retrying (section 5.7).
- **Ch 7**: failure detection and timeouts.
- **Ch 18**: sidecar pattern and service mesh for enforcing timeouts.
- **Ch 24**: resource leaks and cascading failures these patterns prevent.
- **Ch 26**: client retries are part of what makes shuffle sharding effective.
- **Ch 28**: the upstream side: load shedding, rate limiting and 429/Retry-After.
- **Ch 31**: monitoring the integration points.
