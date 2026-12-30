# Chapter 7: Failure detection
*Understanding Distributed Systems, 2nd ed., pages 79–80*

## Core Idea
When no response arrives, a client cannot tell whether the server is slow, has crashed, or the network lost a message. A perfect failure detector is therefore impossible. The best you can do is make an educated guess with a timeout, either when you communicate or ahead of time with pings or heartbeats.

## Frameworks and Mechanisms

**The three indistinguishable cases.** Silence after a request has three possible causes: (1) the server is very slow, (2) the server crashed, or (3) a request or response was delayed or dropped by the network. Without a timeout, the client could wait forever.

**Timeout at communication time.** The client sets a timeout. When it fires, the client treats the server as unavailable and either throws an error or retries the request.
- *Too short*: the client wrongly marks a slow but healthy server as unavailable.
- *Too long*: the client wastes time waiting for a response that will never come.
No value removes both errors, which is why no detector can be perfect. A retry after a timeout can repeat work that already happened, so the request must be idempotent (Ch 5).

**Proactive detection.** A process does not have to wait until it sends a message to learn that the destination is unreachable. It can keep a list of available processes:
- **Ping**: the process periodically sends a request to another process and expects a reply within a set time. If the reply does not arrive, the destination is marked unavailable. The pings keep going, so the process notices when the destination comes back.
- **Heartbeat**: a process periodically sends a message to another. If the receiver gets no heartbeat within a set time, it marks the sender unavailable. When the heartbeats start again, the sender is eventually considered available again.

The difference is the direction. With a ping, the checker sends and expects a reply. With a heartbeat, the monitored process pushes and the observer watches the time between messages.

**Choosing between them.** Use pings or heartbeats for processes that talk to each other often, when you must act as soon as a peer becomes unreachable. Otherwise, detecting the failure when you next communicate is good enough.

## Key Concepts
- **Failure detector**: a mechanism that guesses whether a remote process is unavailable. It can never be perfect.
- **Timeout**: the time to wait before declaring a peer unavailable.
- **Ping**: a periodic check request that expects a reply in time.
- **Heartbeat**: a periodic "I'm alive" message. Its absence for a time window means the sender is unavailable.

## Anti-patterns
- **No timeout on remote calls**: the caller can hang forever.
- **A timeout that is too aggressive**: healthy but slow servers are declared dead, which causes needless errors or retries.
- **A timeout that is too lax**: time is wasted on requests that will never be answered.
- **Treating a timeout as proof that the request did not happen**: the server may have processed it, so a retry needs idempotency.
- **Pings or heartbeats where on-demand detection would do**: the extra traffic is only worth it when you must react to a failure immediately.

## Key Takeaways
1. Put a timeout on every remote call, and decide what happens when it fires: an error or a retry.
2. Tune the timeout between false suspicion and wasted waiting. No value is perfect.
3. Use pings or heartbeats only for peers that interact often and need immediate failure handling.
4. Keep probing a peer marked as down, so you notice when it recovers.

## Connects To
- **Ch 5**: retry after a timeout is only safe for idempotent requests.
- **Ch 6**: partial synchrony is what makes timeout-based guesses useful. In a purely asynchronous model you cannot tell a slow process from a dead one.
- **Ch 8**: timeouts measure elapsed time locally, which is a job for a monotonic clock.
- **Ch 2**: TCP retransmission runs on the same timer-based idea.
