# Chapter 31: Monitoring
*Understanding Distributed Systems, 2nd ed., pages 315–331*

## Core Idea
Monitoring detects user-impacting failures, alerts operators and gives a health overview. Instrument load, internal state and dependencies as pre-aggregated metrics; express user experience as SLIs (good events over total), set SLOs with error budgets, alert on error-budget burn rate rather than raw thresholds, build audience-specific dashboards, and run on call as mitigate first, root-cause second.

## Frameworks and Mechanisms
**Black-box vs white-box.** Black-box reports whether a service is up from the outside and detects symptoms; white-box (application instrumentation, popularized by Etsy's statsd) helps find the root cause. Black-box is mainly for external dependencies (third-party APIs) and for how users perceive the service.
- **Synthetics**: scripts that periodically send test requests to public endpoints, from the regions users are in, measuring duration and success. They catch issues invisible from inside, like connectivity or a DNS outage (the service just sees fewer requests), and cover rarely used APIs.

**Metrics.** A time series of samples (floating-point value plus timestamp) of resource usage or behavior, optionally tagged with key-value labels (region, DC, cluster, node). Every distinct label combination is a separate metric, so labels inflate storage and processing.
- Minimum per service: load (request throughput), internal state (in-memory cache size), dependencies' availability and performance (data store response time). Needs deliberate instrumentation.
- **Event-based** collection: each failure emits an event to a local agent, which batches to a telemetry service (Azure Monitor log-based metrics). Expensive: ingestion load grows with events, and queries aggregate potentially trillions of events.
- **Pre-aggregation**: summarise samples over fixed periods (1 minute, 5 minutes, 1 hour) as sum, average or percentiles, at ingestion (CloudWatch) and optionally with several periods so a query picks the best one. Client-side pre-aggregation in the agent also cuts ingestion cost. Combined, they drastically reduce bandwidth, compute and storage. Cost: you cannot re-aggregate at a finer period afterwards (1-hour aggregates cannot become 5-minute ones).
- Metrics serve alerting and visualization, so they are stored pre-aggregated in a time-series store.

**Service-level indicators (SLI).** A metric measuring one aspect of the service level users get (response time, error rate, throughput), aggregated over a rolling window as an average or percentile. Define as a ratio: good events / total events (0 = broken, 1 = working); ratios also simplify alerting.
- Response time SLI: fraction of requests completed faster than a threshold.
- Availability SLI: successful requests / total requests.
- Measure where it best represents users; clients are most meaningful (whole request path), else the next best (load balancer, service).
- Response times are a right-skewed, long-tailed distribution; use **percentiles**, not averages. Upper percentiles (99th, 99.9th) are **long-tail latencies**; they hit the most important users most, because those make the most requests.
- Reducing tail latency also improves the average case, resiliency and cost.

**Service-level objectives (SLO).** A range of acceptable values for an SLI within which the service is healthy; sets user expectations. An **SLA** is a contract stating what happens (usually financial) when an SLO is missed.
- **Error budget**: the tolerated fraction of failures (e.g., 1% of requests slower than the threshold). When exhausted, repair items take precedence over features. An incident's importance is the budget it burned.
- Multiple windows: short windows force quick action on fixes; long windows guide investment decisions.
- Setting targets: too lenient misses user issues, too strict wastes time on micro-optimizations. 100% reliability is impossible and would not reach users anyway (last mile). Start comfortable and tighten; do not just pick today's achievable number; work backward from what users care about. Anything above 3 nines is very costly with diminishing returns.
- Keep few SLOs, review periodically (support tickets with no SLO degradation means they are too relaxed or miss a use case). Agree with engineers (achievable without toil) and product (good user experience). Per Google's SRE book, an SLO that never wins a priority conversation is not worth having.
- **Chaos testing**: inject controlled failures in production so dependents do not over-rely on actual behavior beyond the SLA, and to validate resiliency mechanisms.

**Alerts.** Trigger an action (automation such as a restart, or paging a human) when a condition holds. Must be actionable without dashboard exploration: a CPU spike is not; an SLO is, because it quantifies user impact.
- **Precision** = significant events / total alerts (low = noisy). **Recall** = significant events that triggered an alert / significant events (low = misses outages). Improving one usually lowers the other.
- **Burn rate** = % of error budget consumed / % of SLO window elapsed. Alerting on burn rate lowers detection time while staying precise.
- **Multi-threshold**: several burn-rate alerts with different severities to improve recall (low rate -> working-hours ticket; high rate -> page).
- Most alerts should be SLO-based; add some for known failure modes not yet designed away (a memory leak: alert that triggers an automated restart when an instance runs out of memory).

**Dashboards.** Decide the audience first, then work backward to charts and metrics.
- **SLO summary dashboard**: for stakeholders across the organization; quantifies user impact during incidents.
- **Public API dashboard**: per endpoint: requests received or messages pulled from a broker, request sizes, auth issues; handling duration, availability and response time of external dependencies; counts per response type, response sizes.
- **Service dashboard**: for the owning team; implementation details plus upstream (load balancers, messaging queues) and downstream (data stores) dependencies; the entry point before drilling into segments, logs and traces.
- Best practices: define dashboards in a DSL and version-control them, updated in the same PR as the code; most important charts at the top; default timezone such as UTC; same time resolution and range for all charts on a dashboard; few data points and metrics per chart; only metrics with similar ranges on one chart (split percentile groups); annotate with description and links to runbooks, related dashboards, escalation contacts, horizontal lines for alert thresholds, vertical lines for deployments; emit error metrics as 0 when no error and 1 on error to avoid gaps.

**Being on call.** Developers operate what they build, so they are incentivized to reduce operational toll and know the system's brick walls. Compensate on-call; expect no feature work; let the on-call engineer improve dashboards and resiliency. Every alert links to dashboards and a runbook; actions go to a shared channel so others can join and handovers are easy. First mitigate (bad artifact: roll back; load beyond capacity: scale out), then find the root cause. Incidents that burned a significant fraction of an error budget get a formal postmortem with repair items. If the error budget is burned or alerts spiral, the team stops feature work until on call is healthy again.

## Key Concepts
- **Black-box / white-box monitoring**: external symptom detection / internal instrumentation for root cause.
- **Synthetics**: scheduled external test requests against public endpoints.
- **Metric label**: key-value tag; each combination is a separate metric.
- **SLI**: ratio of good events to total events for one aspect of service level.
- **SLO**: acceptable range for an SLI; **SLA**: contract on missing an SLO.
- **Error budget**: tolerated failures within the SLO window.
- **Burn rate**: speed at which the error budget is consumed relative to the window.
- **Precision / recall**: share of alerts that are real / share of real issues that alert.
- **Little's Law**: average items in a system = arrival rate x average time in system.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Outlier example: samples | 100 response times | 321 |
| Outlier example: one sample | 10 minutes | 321 |
| Resulting average | nearly 7 seconds | 321 |
| Conversion loss from load delay | 7 percent | 321 |
| Delay causing that loss | 100-millisecond | 321 |
| Little's Law example threads | 2K threads | 321 |
| Little's Law example load | 10K requests per second | 321 |
| Little's Law example response time | 200 ms | 321 |
| Slow request duration in example | 20 seconds | 321 |
| SLO example window | 1 week | 322 |
| Incident budget burn comparison | 20% | 322 |
| Availability beyond which cost rises sharply | 3 nines | 323 |
| Example availability SLO | 99% over 30 days | 325 |
| Budget burned when 1-hour alert fires | 0.14% | 325 |
| Burn rate 2 exhausts budget in | 15 days | 325 |
| Burn rate 3 exhausts budget in | 10 days | 325 |
| Low-severity burn rate | below 2 | 326 |
| Page-worthy burn rate | over 10 | 326 |
| Incident dashboard default | 1-hour range with a 1-minute resolution | 329 |
| Capacity planning default | 1-year range with a 1-day resolution | 329 |

## Worked Example
Availability SLO of 99% over 30 days. Naive alert: availability below 99% in a 1-hour window. When it fires, only 1 hour / 30 days = 0.14% of the error budget has been burned: high recall, low precision, since something is always failing. Lengthening the condition raises precision but delays detection in a real outage. Burn-rate alerting instead: burn rate 1 exhausts the budget in exactly 30 days, 2 in 15 days, 3 in 10 days; a burn rate below 2 is a low-severity working-hours alert, over 10 pages an engineer.

Tail latency and capacity: 2K threads serve 10K requests per second, so by Little's Law each takes 200 ms on average. If 1% of requests start taking 20 seconds (congested switch, relaxed timeouts), another 2K threads are needed for the slow requests alone, so thread count doubles.

## Anti-patterns
- **Averages for latency**: one 10-minute outlier among 100 one-second requests makes the average nearly 7 seconds.
- **Alerting on every metric (CPU, memory spikes)**: not actionable, wakes people for nothing.
- **Picking SLO targets from today's performance**: may become unattainable as load grows.
- **Too many SLOs**: keep few that indicate the service level well.
- **Dashboards as dumping grounds**: forgotten, confusing charts; mixed ranges hide small metrics.
- **Error metrics emitted only on error**: gaps look like a broken emitter.
- **Root-causing before mitigating**: roll back or scale out first.

## Key Takeaways
1. Emit throughput, internal state and dependency health; pre-aggregate, accepting lost re-aggregation.
2. Define SLIs as good/total ratios measured as close to the user as affordable; use percentiles.
3. Set SLOs from user needs with error budgets that drive priority; multiple windows.
4. Alert on burn rate with multiple severities; add targeted alerts for known unfixed failure modes.
5. Build SLO, public API and service dashboards as code, with consistent ranges and annotations.
6. On call: mitigate first, postmortem by budget burned, halt features when reliability slips.

## Connects To
- **Ch 1**: availability and nines.
- **Ch 27**: monitoring integration points; timeouts derived from percentiles.
- **Ch 30**: SLOs, metrics and alerts as rollout health signals.
- **Ch 32**: event logs (section 32.1) and traces for drilling below dashboards.
- **Ch 33**: changing behavior (scale out, toggles) during mitigation.
