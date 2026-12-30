# Chapter 32: Observability
*Understanding Distributed Systems, 2nd ed., pages 333–339*

## Core Idea
A distributed system is never fully healthy, and its emergent behaviors cannot be predicted, so operators debug by forming and validating hypotheses. Observability (a superset of monitoring) provides the granular, context-rich telemetry to do that quickly: one wide structured event per work unit, traces that stitch spans by trace ID, and metrics and traces viewed as derived views of event logs.

## Frameworks and Mechanisms
**Why observability.** Relaxed consistency and resiliency mechanisms (rate limiting, retries, circuit breakers) tolerate many failure modes but add complexity and emergent behavior. Debugging the root cause cannot be automated: the operator hypothesizes (e.g., response-time variance rising for weeks, correlated with traffic, suggests an approaching resource limit) and needs data beyond metrics and charts to validate it. A good platform minimizes time to validate hypotheses, which needs granular events with rich context, because you cannot know up front what will be useful.

**Telemetry stores trade-off.** Metrics live in time-series stores: high throughput, poor with high dimensionality. Event logs and traces live in stores that handle high dimensionality but struggle with high throughput. Metrics are mainly for monitoring; logs and traces mainly for debugging. Monitoring detects symptoms; observability also explains root causes.

**Logs.** An immutable list of time-stamped events: free-form text, or structured (JSON, Protobuf) as key-value bags. Emitted by services and by dependencies (brokers, proxies, data stores); usually written to disk files and shipped asynchronously by an agent to a collector (ELK stack, CloudWatch logs).
- Strengths: trace a symptom (an instance crash) back to its root cause; investigate long-tail behavior that averages and percentiles hide, such as why one specific request fails.
- Costs and risks: synchronous logging libraries that block on disk writes add overhead; a disk filled by logging loses logs or breaks the instance; ingestion and storage are expensive (binary structured logs are cheaper than text but still high-dimensional); low signal-to-noise ratio because logs are fine-grained and service-specific.

**Wide event per work unit (logging best practice).**
- Store all data about a work unit (a request, or a message pulled from a queue) in a single event; pass a context object holding the event along the code path.
- Include who created it, what it was for, success or failure, and measurements of how long operations took.
- Instrument every network call in the work unit and log its response time and status code.
- Sanitize: strip sensitive properties such as users' personal data.
- Include the request or message identifier in every event so caller and callee events can be joined when a remote call fails.

**Controlling log cost.**
- Logging levels (debug, info, warning, error) controlled by a dynamic knob: raise verbosity during an investigation, lower it otherwise.
- Sampling: log only every nth event; prioritize by signal-to-noise, sampling failed requests at a higher frequency than successful ones.
- Collector-side rate limiting, since volume grows with nodes and a bug can cause excessive logging.
- Emit in-memory aggregates (metrics) instead of raw logs, at the cost of drill-down.

**Traces.** Capture the whole lifespan of a request across services. A trace is a list of causally related spans; a span is an interval for a logical operation or work unit with key-value pairs.
- On request start, assign a unique trace ID; propagate it at every fork in local execution (thread to thread) and from caller to callee (e.g., HTTP headers). Each stage emits a span containing the trace ID when it ends; a collector (Open Zipkin, AWS X-Ray) stitches spans into the trace.
- Uses: debug specific requests from support tickets; rare issues affecting a tiny fraction of requests; issues common to a large fraction sharing something (slow requests hitting a subset of instances); find bottlenecks in the end-to-end path; **resource attribution** (which users hit which downstream services in what proportion) for rate limiting or billing.
- Hard to retrofit: every component in the path, including third-party frameworks, libraries and services, must propagate the trace context. The service mesh pattern can help retrofit it.

**Putting it together.** Event logs are fine-grained and service-specific: one event cannot explain a whole multi-service request or a service's health. Metrics and traces are derived views of event logs optimized for those cases: a metric aggregates counters or observations over many events (backends can roll counters in events into metrics at ingestion); a trace aggregates all events of one request's lifecycle into an ordered list (emit span events and let the backend assemble them).

## Key Concepts
- **Observability**: tools giving granular insight into a production system to understand its emergent behaviors; a superset of monitoring.
- **Log**: immutable list of time-stamped events.
- **Work unit**: a request or a message pulled from a queue.
- **Trace / span / trace ID**: causally related spans of one request / one timed operation / identifier propagated across threads and calls.
- **Resource attribution**: which users hit which downstream services, in what proportion.
- **Sampling**: emitting only a subset of events to cut volume.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Logging levels | debug, info, warning, error | 337 |

## Anti-patterns
- **Relying on metrics alone to validate hypotheses**: they cannot explain why a specific request fails.
- **Blocking, synchronous logging**: adds overhead; unbounded logging can fill disks and break the instance.
- **Scattering a work unit's data across many log lines**: forces joins; build one event per work unit.
- **Events without the request or message ID**: caller and callee cannot be correlated.
- **Logging personal data**: sanitize events.
- **Uniform sampling of successes and failures**: failures carry more signal; sample them more.

## Key Takeaways
1. Emit one structured, sanitized event per request or consumed message, carried in a context object, with timings and every downstream call's latency and status.
2. Put the request or message ID in every event so events can be joined across services.
3. Control cost with dynamic log levels, outcome-weighted sampling and collector rate limits.
4. Propagate a trace ID across threads and network calls; use traces for rare requests, bottlenecks and resource attribution.
5. Design telemetry as events from which metrics and traces are derived.

## Connects To
- **Ch 18**: service mesh can retrofit trace propagation.
- **Ch 28**: resource attribution feeds rate limiting and billing.
- **Ch 30**: the review checklist asks whether a change includes metrics, logs and traces.
- **Ch 31**: monitoring, metrics, pre-aggregation and service dashboards as the entry point before logs and traces.
- **Ch 33**: dynamic knobs such as log verbosity are configuration changed at run time.
