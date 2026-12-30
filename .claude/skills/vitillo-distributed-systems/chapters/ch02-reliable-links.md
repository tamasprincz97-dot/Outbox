# Chapter 2: Reliable links
*Understanding Distributed Systems, 2nd ed., pages 31–42*

## Core Idea
TCP builds a reliable, ordered byte stream on top of best-effort IP. It does this with sequence numbers, acknowledgments, retransmission, checksums, flow control and congestion control. The price is connection setup cost and throughput that depends on round-trip time. Building a reliable abstraction on an unreliable one is a pattern that comes back throughout distributed systems.

## Frameworks and Mechanisms

**The internet protocol suite (Part I introduction).** Processes communicate through a stack of protocols. Each layer builds on the one below it.
- *Link layer*: Ethernet and Wi-Fi on local links. Switches forward packets by destination MAC address.
- *Internet layer*: IP routes packets between machines on a **best-effort** basis, so packets can be dropped, duplicated or corrupted. Routers forward each packet to the next hop.
- *Transport layer*: carries data between processes, addressed by port numbers. TCP is the main protocol here.
- *Application layer*: HTTP, DNS and the like, which is where applications usually work.
The abstractions leak. Without knowing the lower layers, you cannot troubleshoot network problems.

**Routing.** IP handles addressing (IPv6 is 128-bit). Each router looks up the next hop in its local routing table. BGP builds those tables and shares them between routers. IP does not guarantee delivery, and an overloaded router drops packets.

**Reliability.** TCP splits the byte stream into numbered **segments**, so the receiver can detect gaps and duplicates. The receiver must acknowledge every segment. If no acknowledgment arrives, a timer fires on the sender and the segment is sent again. A checksum checks each segment's integrity.

**Connection lifecycle.** The OS keeps the connection state in a **socket**. Simplified, a connection is opening, established or closing (the real state machine has more states). The server must already be listening. The **three-way handshake**:
1. The sender picks a random sequence number x and sends SYN.
2. The receiver increments x, picks a random y, and sends SYN/ACK.
3. The sender increments both and sends ACK together with the first application bytes.
The handshake costs one full round trip during which no data moves, so bandwidth is effectively zero until the connection is open. Closing takes several round trips. A closed socket then sits in **TIME_WAIT** for several minutes and discards late segments, so they cannot be mistaken for part of a new connection.

**Flow control.** This protects the receiver. The receiver buffers segments the application has not read yet, and reports the free buffer size in every acknowledgment. A sender that follows the protocol never sends more than fits. It is rate limiting per connection, rather than per API key or IP.

**Congestion control.** This protects the network. The **congestion window** is the number of segments that may be in flight without an acknowledgment. It starts at a system default and grows exponentially with each acknowledged segment up to a limit. That means a new connection cannot use the full network capacity straight away. When a timeout reveals a lost segment, **congestion avoidance** shrinks the window. After that, time passing grows the window and timeouts shrink it (CUBIC).

**Bandwidth is a function of latency.** Bandwidth = WinSize / RTT. TCP can only tune the window, not the RTT, so a shorter RTT uses the network better and ramps up faster.

**Custom protocols on UDP.** UDP is TCP without the reliability and stability mechanisms. It is connectionless and sends size-limited **datagrams**, with no sequence numbers, no acknowledgments, and no flow or congestion control. Use it to build custom protocols that keep only the guarantees you need. HTTP/3 is built on UDP. It fits real-time state such as multiplayer game snapshots: a lost snapshot is already stale, and TCP's redelivery would make the experience worse.

## Key Concepts
- **Segment**: a numbered piece of the TCP byte stream, acknowledged by the receiver.
- **Socket**: the OS object that tracks a connection's state.
- **TIME_WAIT**: the post-close state that throws away delayed segments from the old connection.
- **Receive buffer**: holds data not yet read by the application. Its size drives flow control.
- **Congestion window**: the maximum number of unacknowledged segments in flight.
- **Cold-start penalty**: the handshake round trip plus the slow growth of the window on a new connection.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| IPv6 address space | 128-bit | 35 |
| Handshake cost | a full round-trip | 37 |
| TIME_WAIT duration (several minutes) | several min | 38 |
| Maximum theoretical bandwidth (WinSize / RTT) | Bandwidth = WinSize | 41 |

## Anti-patterns
- **Opening and closing connections rapidly**: sockets pile up in TIME_WAIT until the socket limit is reached and new connections fail. Use connection pools.
- **Closing a connection you will reuse soon**: you pay the handshake and the window ramp-up again. Keep it open.
- **Servers far from clients**: a long RTT slows setup and caps bandwidth.
- **TCP for real-time data that goes stale**: retransmitting obsolete data makes things worse. Use UDP.

## Key Takeaways
1. Reuse connections through pools. Both the handshake and TIME_WAIT make churn expensive.
2. Reduce RTT by putting servers near clients. It drives both setup time and throughput.
3. Expect a new connection to be slow at first while the congestion window grows.
4. Pick UDP only when you need just part of TCP's guarantees.

## Connects To
- **Ch 3**: TLS adds encryption, authentication and integrity on top of TCP.
- **Ch 5**: HTTP runs on TCP. HTTP/3 runs on UDP to avoid head-of-line blocking.
- **Ch 6**: TCP is a reliable link built on a fair-loss link.
