# Runtime, allocation and memory: long material (2027-01-02, main 7da34c95)

MEASURED = a probe of this audit or a gate/record in the repository. READ = file:line or URL. REASONED = neither.
Bytes count on any machine. Times and working sets below are leads.

## 1. Where a message still allocates

512 B body, .NET 10, no trace listener unless said. Alone = groups of 1, 16 = full groups of 16.

| Step | Bytes for a message | Whose | Can it be zero? |
|---|---|---|---|
| Publish, array writer, one commit | 2,232 median | Npgsql connection about 180, unit of work about 210, the rest command, batch, tasks | The unit of work: yes, work in progress, not published. Npgsql's part: no |
| Dispatcher core: claim, hold, complete | 0.0 (warm) | - | Is zero |
| Dispatcher, listener on | 208 to 218 for a traced row | `Activity` link and context | For an unsampled trace: yes, OUT-4 |
| Publish to RabbitMQ with a confirm | 352 to 356 | RabbitMQ.Client | No, without a client of our own |
| Publish to NATS | 1,912 | client about 1,570 | Ours, about 340: partly |
| Receive and acknowledge | 722 to 761 | RabbitMQ.Client: properties, header dictionary, strings | No. RMQ-4 (own receiver) measured 7, waits for a quiet host |
| Group and inbox, 16 | 53 to 128 | ours + Npgsql, shared by the group | Nearly is |
| Group and inbox, alone | 772 to 832 | mostly one Npgsql batch and its tasks | No: one transaction for each message |
| DI scope | 21 in 16, 336 alone | Microsoft.Extensions.DependencyInjection | By a singleton handler: yes |
| Decoded message | the object itself; 320 for a positional record against 64 with `init` (MSG-7) | the user's type | No |
| Trace listener on (before #131, which removed one closure a span) | 472 alone, 282 in 16 | `Activity`, 144 of it for parsing the parent string | The 144: yes (two strings, `TraceParentUtf8`) |
| `IHandleInTransaction<T>`, one event | 1,427 | Npgsql commands | No |
| EF Core, pooled context | see section 3 | EF Core change tracker and SaveChanges | No |

Gates in CI (`RabbitMqReceiverTests`, `WarmReceiver_StaysInsideItsAllocationGate`): 937 in 16 (limit 1,300), 2,114 alone (limit
2,400), singleton handler, no listener, **without the decoded message and without an outgoing event**. They must not be divided
into the figures of section 3, which contain both.

## 2. Native AOT probe

A worker with `AddMessaging(m => m.UseNpgsql(...).UseRabbitMq(...).AddHandler<First>().AddHandler<Second>())`, built with
`PublishAot`, `TrimmerSingleWarn=false`, net10.0, linux-x64. First receives `OrderPlaced` and publishes `OrderShipped` through the outbox.
Second receives that. PostgreSQL 17.11 and RabbitMQ 4.4 in containers.

| | Result (MEASURED) |
|---|---|
| Warnings, library unchanged | 18, in 15 member/code pairs, all in our packages; none from RabbitMQ.Client 7.3.1, Npgsql 10.0.3, DotNext |
| Library unchanged | compiles, fails at the start: no constructor for `First` (it was trimmed) |
| With `[DynamicallyAccessedMembers(Interfaces or PublicConstructors)]` on `AddHandler<THandler>` and the route types rooted | both handlers run, dynamic code off |
| Binary, working set, time to both handled | 17.4 MB; 32 to 33 MiB against 76 MiB with the JIT; 81 to 245 ms against 947 to 1,138 ms (leads) |

### Two shapes, both ran

A. No new API. Generic code is shared for all classes, so it is enough that the route types exist once:

```csharp
public MessagingBuilder AddHandler<[DynamicallyAccessedMembers(Interfaces | PublicConstructors)] THandler>() where THandler : class;

[DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(HandlerRoute<>))]
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ScopedHandlerRoute<>))]
// plus one instantiation over a class that the compiler can see
```

It needs a suppression of IL3050 with its reason, and a check at the start that refuses a message type that is a struct when
`RuntimeFeature.IsDynamicCodeSupported` is false.

B. A typed overload, no suppression, structs included:

```csharp
public MessagingBuilder AddHandler<[DynamicallyAccessedMembers(Interfaces | PublicConstructors)] THandler, T>() where THandler : class, IHandle<T>
{
    Typed[(typeof(THandler), typeof(T))] = static (instance, json) => instance is null
        ? new ScopedHandlerRoute<T>(typeof(THandler), (JsonTypeInfo<T>)json)
        : new HandlerRoute<T>((IHandle<T>)instance, (JsonTypeInfo<T>)json);
    return AddHandler(typeof(THandler));
}
```

The task takes A: nothing new to learn, and the same line works with and without AOT.

### Warnings by member

| Member | Codes |
|---|---|
| `MessagingBuilder.Register()` | IL2026, IL3050 |
| `MessagingBuilder.HandlerDescriptor` constructor | IL2067 |
| `MessagingBuilder.HandledBy` | IL2070 |
| `HandlerEndpoints.Route` | IL3050 |
| `HandlerEndpoints.InstanceOf` | IL2067 |
| `HandlerEndpoints.NeedsNoScope` | IL2070 |
| `SystemTextJsonOutboxSerializer.Serialize(Object, Type, IBufferWriter)`, `Serialize<T>(T, IBufferWriter)`, constructor with options | IL2026, IL3050 each |
| `MassTransitContent.CorrelationProperty` | IL2070, IL2075 |

Not covered by the probe: `IHandleInTransaction<T>`, `Use<TFilter>`, `PublishFaults`, Zstd, MessagePack, MemoryPack, EF Core, every other
transport. `AddHandlers(assembly)` cannot work with trimming and gets `[RequiresUnreferencedCode]`.

## 3. Comparison probe: bytes of the consuming process for a message

Same work for every row of the first table: take an `OrderPlaced` from a quorum queue, insert one row, deduplicate, publish one
`Shipped` through the library's outbox, until it is in a queue. The filler is another process. All allocations of the process
count (`GC.GetTotalAllocatedBytes(true)`, heap count fixed with `DOTNET_GCDynamicAdaptationMode=0`), Workstation GC, .NET
10.0.16, warm-up of 4,000 to 8,000 messages, then 5,000 (8,000) messages in a round, two (three) rounds. The rows in the
table were counted: no message was lost or handled twice.

| Arm | Rounds, 512 B | Rounds, 8 KiB | Commits for a message |
|---|---|---|---|
| This library, `IHandle<T>`, groups of up to 16 | 2,234 / 2,249 / 2,253 | 17,614 / 17,630 | about 0.10 |
| the same, scoped handler | 2,287 / 2,302 | - | about 0.10 |
| This library, `IHandle<T>`, groups of 1, 16 at once | 3,327 / 3,378 | 18,730 / 18,721 | 1 |
| the same, scoped handler | 3,689 / 3,723 | - | 1 |
| This library, EF Core (`IHandleInTransaction<T>`, pooled context) | 19,011 / 18,864 | - | 1 |
| Wolverine 7.4.3, durable inbox and outbox, EF Core, **context not pooled** | 90,855 / 90,700 | 129,163 / 129,106 | 1 |
| the same with a pooled context and its tables mapped by hand, one round of 3,000 | 43,751 | - | 1 |
| MassTransit 8.5.12, EF Core outbox and inbox, pooled context (third run of 3,000: 384,854) | 385,254 / 385,275 | 415,938 / 416,014 | 1 |

Without any persistence and without an event (the other frameworks at their cheapest, no counterpart here):

| Arm | Rounds, 512 B |
|---|---|
| Wolverine 7.4.3 inline | 3,741 / 3,748 |
| MassTransit 8.5.12 | 9,934 / 9,630 |

What may be said:

- EF Core against EF Core, one commit for a message, 512 B: 19 KB against 44 KB for the pooled Wolverine arm (2.3 times) and
  385 KB for MassTransit (20 times). With the registration of Wolverine's own documentation (`AddDbContextWithWolverineIntegration`,
  not pooled) it is 91 KB (4.8 times). Give the 2.3 first, because more than half of the 91 is the context and not Wolverine.
- MassTransit's figure is no fault of the setup: EF's own counters show 9 `SaveChanges` and 8 cached queries for each message (63,000
  and 55,999 for 7,000 messages) and 4 misses of the query cache in total. Wolverine has 1 `SaveChanges` and no query.
- The pooled Wolverine arm is one round on a setup its documentation does not show: a lead until it is repeated.
- Plain Npgsql against EF Core is another comparison: the two others have no handler with plain SQL in this probe. Whether
  Wolverine 7 offers one for PostgreSQL alone was not checked.
- Never divide a figure in groups of 16 by one of groups of 1, and never divide by a CI gate of section 1.

What may not be said: anything about time. And the settings of the two others are mine, from their documentation; their
authors might do better. Wolverine ran with Npgsql 11.0.0, because its 7.4.3 package asks for it, the others with 10.0.3.
Wolverine's code was compiled at the start (`TypeLoadMode.Dynamic`), which its own harness also does
(https://github.com/JasperFx/wolverine/issues/6093); it changes the start, not the code that runs.

Sources of the probe: `allocation/src/cmp` (`ours`, `mt`, `w7`, `shared/Shared.cs`),
raw output `allocation/results.txt` and `last.txt`.

## 4. Code generation of Wolverine

- Wolverine 7 writes an adapter class for each handler. In the production profile it loads only code written before
  (`TypeLoadMode.Static`, `dotnet run -- codegen write` in the build) and fails at the start when a type is missing. Roslyn, about
  100 MB, is a package of its own for the other mode. https://wolverinefx.net/guide/codegen
- What it buys them: no reflection for a message, method injection, middleware woven in.
- Here a message takes one virtual call to `HandlerRoute<T>` and one interface call to the handler. There is no reflection
  after the start and no generated file. A scoped handler costs a DI scope. So code generation has nothing to remove here
  but the DI scope: 336 B alone, 21 B in 16.
- Native AOT there: most packages are marked compatible and native binaries run in their CI; a table of lanes lists no
  RabbitMQ and no lane with PostgreSQL alone. https://wolverinefx.net/guide/aot.html

## 5. Memory recipe (GC-4)

The table stands in `docs/performance/messaging-performance-guide-2026-12-31.md`, section 5, GC-4. It has never been copied to
`docs/guide.md`. Checked again: DATAS is the default since .NET 9 for Server GC, one CPU gives Workstation GC, the heap limit in a
container is 75% of its memory unless set (https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector,
https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/datas). Its last sentence, "native AOT is not supported", changes with
the first task.

## 6. Buffers kept by a thread

| Buffer | Where | Kept up to |
|---|---|---|
| zstd scratch | `ZstdDictionaryOutboxSerializer.cs`, `t_scratch` | 1 MiB |
| MessagePack scratch, two | `MessagePackOutboxSerializer.cs:114-168` | see there |

They are `ArrayBufferWriter<byte>` that start at 4 KiB and grow by doubling. Above 85,000 B they live on the LOH, once for each
thread that saw such a body, and no more is allocated for the next body. The audit's 64 KiB limit would do the opposite of what
it wants: a body of 100 KB would allocate a new large array each time (REASONED from the code). Better is a rented array, and
only when GC-8's rule (more than 10% of the live heap in the soak) is met.
