# Chapter 5: APIs
*Understanding Distributed Systems, 2nd ed., pages 53–69*

## Core Idea
A service's API is the inbound adapter that turns messages from the link into calls on the business logic. With request-response over HTTP, the decisions that matter are the serialization format, safe and idempotent methods, status codes that tell the client whether to retry, backward-compatible evolution, and idempotency keys. The idempotency key must be stored atomically with the effect it guards, so that retries are safe.

## Frameworks and Mechanisms

**Direct and indirect communication.** Direct communication needs both processes up at the same time. Indirect communication goes through a broker: the sender writes to a **message channel** and the receiver reads from it. Use indirect communication when that guarantee is not needed or is hard to achieve. This chapter covers direct **request-response**, which works like a function call across the network.

**Serialization format.** Textual formats such as JSON are self-describing and human-readable, but more verbose and slower to parse. Binary formats such as Protocol Buffers are leaner and faster, but not readable. The format also decides how hard the message is to evolve.

**Sync and async.** A synchronous client blocks a thread while it waits, which wastes the thread. An asynchronous client registers a callback. async/await (JavaScript, C#, Go) hides the callbacks. Internal server-to-server APIs usually use a fast RPC framework such as gRPC. Public APIs use HTTP, because browsers can call it easily.

**REST principles.** Requests are stateless: each one carries everything needed to process it. Responses are labelled cacheable or non-cacheable, and a cacheable response can be reused for a later equivalent request.

**HTTP versions.**
- *HTTP 1.1*: text messages with a start line, headers and an optional body. Connections stay open by default, but requests are serialized: the next request waits for the previous response (**head-of-line (HOL) blocking**). Pipelining still blocks behind one slow response. The usual way to get more throughput is multiple connections, which cost memory and sockets.
- *HTTP 2*: a binary protocol that **multiplexes** concurrent streams on one connection. One lost TCP packet still blocks every stream.
- *HTTP 3*: built on UDP with its own transport. A packet loss interrupts only one stream.

**Resources and URLs.** A URL identifies a resource: protocol, hostname, resource name and query string (`/products?sort=price`). Without the query string it is an endpoint. URLs model relationships (`/products/42/reviews`), but deeper nesting makes the API more complex. Content negotiation headers choose the representation, usually JSON.

**Request methods.** POST creates, GET reads (and filters, paginates and sorts with the query string), PUT updates, DELETE deletes. A **safe** method has no visible side effects and can be cached. An **idempotent** method has the same end result whether it runs once or many times.

| Method | Safe | Idempotent |
|---|---|---|
| POST | No | No |
| GET | Yes | Yes |
| PUT | No | Yes |
| DELETE | No | Yes |

**Status codes and the retry decision.** Use the API's retry contract with the status code. Permanent client errors need correction. A rate limit may clear later, and HTTP 429 may indicate the wait in `Retry-After`. A server error can be permanent or occur after the operation took effect. See [RFC 6585, section 4](https://datatracker.ietf.org/doc/html/rfc6585#section-4) and ch27–28.

**OpenAPI (an IDL).** A language-independent YAML description of endpoints, methods, status codes and JSON schemas. Tools generate documentation, server adapter skeletons and client SDKs from it. OpenAPI evolved from Swagger.

**Evolution.** Breaking changes happen at two levels. At the *endpoint* level: renaming a path, or making an optional query parameter mandatory. At the *message* level: an incompatible schema change, such as changing `category` from string to number, which breaks old deserializers. The same applies to Protocol Buffers. Version REST APIs (`/v1/products/`) for the breaking changes you cannot avoid, but by default evolve backward-compatibly. It is less elegant but practical.

**Idempotency keys.** After a timeout the client cannot tell whether the server processed the request. PUT and DELETE can be retried as they are. POST cannot, because a retry may create a duplicate. Do not push reconciliation onto the client. Make POST idempotent on the server instead:
1. The client attaches a unique identifier (a UUID), for example in an `Idempotency-Key` header as Stripe does.
2. The server stores every identifier it has seen. If the identifier is new, it records it and executes the request. Identifiers can be purged after some time.
3. **Atomicity**: recording the identifier and executing the request must succeed or fail together. If the server records the identifier and then crashes before executing, every retry becomes a silent no-op. When the identifiers and the resources live in the same database, wrap both in one ACID transaction. If the handler calls other services, you need coordination (section 13.2).
4. **The duplicate response**: return the same response as the first request (for example 201 Created), not a special "already exists" status.
5. **Least astonishment**: if A creates a resource, B deletes it, and A retries, A should still get the original creation response, not an error about the deleted resource.

**Part I summary.** Modern frameworks make a remote call look like a local one, but the complexity leaks. Socket pools run out, TLS certificates expire, DNS servers go down, routers get congested and drop packets, and non-idempotent requests leave unexpected states. The fastest, safest and most reliable network call is the one you don't have to make.

## Key Concepts
- **Inbound adapter / API**: translates IPC messages into service interface calls.
- **Message channel (broker)**: the intermediary in indirect communication.
- **HOL blocking**: a request or stream that waits behind an earlier one on the same connection.
- **Safe method**: no visible side effects, so it can be cached.
- **Idempotent method**: repeating it leaves the same end state as running it once.
- **Idempotency key**: a unique request identifier the server uses to find duplicates.
- **Upstream / downstream**: if A calls B, B is A's downstream dependency and A is B's upstream. Conventions differ between texts.
- **IDL**: a language-independent API definition used to generate code.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| HTTP 2 adoption | about half of the most-visited websites | 57 |
| Example version prefix | /v1/products/ | 64 |
| Example OpenAPI version | openapi: 3.0.0 | 62 |

The HTTP 2 figure is for early 2020.

## Worked Example
**Catalog service.** The interface has `GetProducts`, `GetProduct`, `AddProduct`, `DeleteProduct` and `UpdateProduct`. The HTTP adapter maps `GET /products` to `GetProducts(...)` and turns the result into a response. The other routes are `POST /products` (returns the new URL), `GET /products/42`, `PUT /products/42` and `DELETE /products/42`. Product 42 is `{"id": 42, "category": "Laptop", "price": 999}`. The OpenAPI document defines `/products` GET with an optional `sort` query parameter, a 200 response holding an array of `ProductItem` (required `id`, `name`, `category`), and a 400 for bad input. If a `POST /products` times out and is retried without an idempotency key, the catalog gets two identical products. With a key stored in the same transaction as the insert, the retry returns the original 201.

## Anti-patterns
- **Retrying by status class alone**: distinguish permanent failures from rate limits and check whether replay is safe.
- **Recording the idempotency key apart from the effect**: a crash between the two turns every retry into a no-op.
- **Returning a different status for a detected duplicate**: the client then needs a separate code path. Replay the original response.
- **Client-side duplicate reconciliation**: complexity belongs on the server.
- **Breaking changes without versioning**: every client has to change at once, including ones you do not control.
- **Many HTTP 1.1 connections to get throughput**: each one costs memory and sockets. HTTP 2 multiplexes instead.
- **Treating a remote call like a local one**: it has failure modes a local call does not.

## Key Takeaways
1. Make every mutating endpoint retry-safe. Store the idempotency key and the effect in one transaction, and replay the first response.
2. Classify retryability using the status, API contract, and operation's idempotency. Rate-limited retry-safe requests may retry after the indicated `Retry-After` if the caller's deadline and retry budget allow it. A 5xx can be permanent or leave the operation's outcome unknown.
3. Evolve schemas and endpoints backward-compatibly, and keep versioned URLs for unavoidable breaks.
4. Use binary RPC (gRPC) internally and HTTP/JSON externally.
5. Avoid the network call when you can.

## Connects To
- **Ch 1**: the API is the inbound adapter of ports and adapters.
- **Ch 2**: HOL blocking in HTTP 2 comes from TCP. HTTP 3 moves to UDP to avoid it.
- **Ch 7**: timeouts are why the client cannot know the outcome, which is why idempotency matters.
- **Ch 6**: deduplicating at the receiver turns a fair-loss link into a reliable link, the same idea as idempotency keys.
