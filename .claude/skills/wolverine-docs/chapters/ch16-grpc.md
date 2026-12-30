# Chapter 16: gRPC with Wolverine

## Core Idea
`WolverineFx.Grpc` exposes ordinary Wolverine handlers as ASP.NET Core gRPC services. The service class is a thin shim (hand-written or generated) forwarding to `IMessageBus.InvokeAsync` / `StreamAsync`; the handler never references gRPC. Think "a messaging handler with a richer edge contract". It is optional: only needed if you want gRPC as another edge protocol.

## Frameworks Introduced
- **Bootstrap** - `AddCodeFirstGrpc()` (protobuf-net.Grpc) and/or `AddGrpc()` (Grpc.AspNetCore), then `AddWolverineGrpc()` and `app.MapWolverineGrpcServices()` after `UseRouting()`.
- **Code-first** - `[ServiceContract]` interface; either write a class named `*GrpcService` (optionally deriving `WolverineGrpcServiceBase`, which exposes `Bus`) or put `[WolverineGrpcService]` on the interface so Wolverine generates `{Name}GrpcHandler`; `IncludeCodeFirstContract<T>()` avoids referencing Wolverine from the contracts assembly.
- **Proto-first** - `abstract` class with `[WolverineGrpcService]` subclassing the generated `{Service}Base`; Wolverine generates the overrides.
- **Typed clients** - `services.AddWolverineGrpcClient<T>(o => o.Address = ...)`: propagates `correlation-id`, `tenant-id`, `parent-id`, `conversation-id`, `message-id` and translates `RpcException` back into typed .NET exceptions (original kept as `InnerException`).
- **gRPC-scoped middleware and policies** - `grpc.AddMiddleware<T>(filter?)` and `IGrpcChainPolicy`; `opts.Policies.AddMiddleware` does NOT reach gRPC chains.

## Key Concepts
- **Service shim** - one-line forwarder; discovery runs four passes (hand-written delegation wrapper, generated code-first, proto-first, direct mapping).
- **`WolverineGrpcExceptionInterceptor`** - registered by `AddWolverineGrpc`; maps exceptions to `StatusCode`; covers unary, server and client streaming, NOT bidirectional.
- **AIP-193 mapping** - see table; override with `grpc.MapException<T>(StatusCode)` (checked before the built-in table, after rich details).
- **Rich errors (opt-in)** - `opts.UseGrpcRichErrorDetails(cfg => cfg.MapException<T>(code, (ex, ctx) => details))` packs `google.rpc.Status` into `grpc-status-details-bin`; `UseFluentValidationGrpcErrorDetails()` (package `WolverineFx.FluentValidation.Grpc`) turns `ValidationException` into `BadRequest` field violations; `IGrpcStatusDetailsProvider` for providers with scoped dependencies. This is the gRPC analogue of ProblemDetails.
- **`Validate` convention** - static `Validate`/`ValidateAsync` on the service class returning `Status?`; non-null throws `RpcException` before the handler. Not woven for client/bidi streaming.
- **Streaming** - server: handler returns `IAsyncEnumerable<T>` with `[EnumeratorCancellation]`, bridged by `Bus.StreamAsync<T>`; client: `Bus.StreamAsync<TReq,TResp>(IAsyncEnumerable<TReq>)` generated for both styles; bidi: manual per-item bridge (the code-first interface shape is not generated).
- **Multi-tenancy** - `grpc.TenantId.IsRequestHeaderValue("tenant-id") / IsClaimTypeNamed / DefaultIs`; sets `IMessageBus.TenantId` before forwarding; Wolverine-to-Wolverine hops round-trip by default.
- **Idempotency** - `[Deduplicated]` on an RPC reads metadata `idempotency-key`; repeat -> `AlreadyExists`, missing -> `InvalidArgument`; needs `MessageDeduplicationMode`.
- **Sagas** - start/continue sagas through RPCs; saga identity must ride on the message body.

## Mental Models
- Use proto-first for contracts that non-.NET or external partners consume (buf breaking checks); code-first for internal .NET-to-.NET services deployed together.
- Throw domain exceptions in handlers, not `RpcException`, to keep handlers reusable over messaging and HTTP.
- One handler can serve a RabbitMQ message, an HTTP endpoint and an RPC; gRPC adds streaming, and the client `CancellationToken` flows into the handler.

## Anti-patterns
- Putting business logic in the shim.
- Expecting the interceptor to translate errors on bidi streams (items may already have been written).
- Registering gRPC middleware through `Policies.AddMiddleware` (silently skipped).
- Streaming handlers with only synchronous `yield return` and no `await Task.Yield()` or real I/O (blocks a thread).
- Relying on `Validate` for streaming RPCs.

## Code Examples
```cs
builder.Services.AddCodeFirstGrpc();
builder.Services.AddWolverineGrpc(g => {
    g.MapException<OrderNotFoundException>(StatusCode.NotFound);
    g.TenantId.IsRequestHeaderValue("tenant-id");
    g.AddMiddleware<GrpcAuthMiddleware>();
});
app.MapWolverineGrpcServices();
```
```cs
[ServiceContract, WolverineGrpcService]
public interface IGreeter {
    Task<GreetReply> Greet(GreetRequest r, CallContext c = default);
    IAsyncEnumerable<GreetReply> Stream(StreamReq r, CallContext c = default);
}
```

## Reference Tables
| Exception | StatusCode |
|---|---|
| OperationCanceled | Cancelled |
| Timeout | DeadlineExceeded |
| Argument* | InvalidArgument |
| KeyNotFound / FileNotFound / DirectoryNotFound | NotFound |
| UnauthorizedAccess | PermissionDenied |
| InvalidOperation | FailedPrecondition |
| NotImplemented / NotSupported | Unimplemented |
| RpcException | passed through |
| anything else | Internal |

| Concern | HTTP | gRPC |
|---|---|---|
| Registration | `MapWolverineEndpoints` | `MapWolverineGrpcServices` |
| Errors | ProblemDetails | StatusCode + `google.rpc.Status` |
| Middleware | `IHttpPolicy`, `opts.AddMiddleware` | `IGrpcChainPolicy`, `grpc.AddMiddleware` |
| Dedup key | `Idempotency-Key` header -> 409 | `idempotency-key` metadata -> AlreadyExists |
| Tenant | `opts.TenantId` | `grpc.TenantId` |

## Worked Example
Order lookup shared by messaging and gRPC:
```cs
public static OrderReply Handle(GetOrder r, IOrderStore store) =>
    store.Find(r.OrderId) ?? throw new KeyNotFoundException(r.OrderId);   // client sees NotFound
// caller
services.AddWolverineGrpcClient<IOrderService>(o => o.Address = new Uri("https://orders:5001"));
```
Server startup: `AddWolverineGrpc()` -> `MapWolverineGrpcServices()`; inspect with `dotnet run -- describe` and `wolverine-diagnostics codegen-preview --grpc Greeter`. mTLS stays a Kestrel/channel concern; the docs describe nothing Wolverine-specific for it.

## Key Takeaways
1. gRPC support is a shim over the bus; handlers stay transport-agnostic.
2. Pick code-first or proto-first per service; both can coexist.
3. Error semantics follow AIP-193 automatically; rich details are opt-in.
4. Streaming is first-class via `IAsyncEnumerable<T>`; bidi is manual and un-intercepted.
5. Use `AddWolverineGrpcClient<T>` for envelope and typed-exception propagation between Wolverine services.
6. For this payment system gRPC is optional and not part of the RabbitMQ/MassTransit migration path.

## Connects To
ch14/ch15 (HTTP equivalents); message bus (`StreamAsync`), sagas, idempotency, multi-tenancy and FluentValidation chapters.

## Source pages
docs/guide/grpc/index.md, handlers.md, contracts.md, errors.md, streaming.md, client.md, multi-tenancy.md, deduplication.md, sagas.md, samples.md
