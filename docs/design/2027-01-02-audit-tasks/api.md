# Ease of use: the five programs, the counts and the designs

Marks: MEASURED = run by me on 2027-01-02, READ = file:line on main 7da34c95 or a URL, REASONED = derived, not run.
Sources of the programs: `api/{mt,wolv,own}/P1..P5.cs`. All 15 compile against the real packages:
MassTransit 8.5.12, WolverineFx 7.4.3, and this library (commit 875a4064, whose code is equal to main; only documents differ).
MassTransit 9 was not compiled (licence); its docs show the same calls (https://masstransit.massient.com/concepts/consumers).

## 1. Counts (MEASURED, `api/count.py`)

Code lines without usings, namespace, blank lines and lines with only brackets. "New names" are the library names a user must know for that program; from
program 2 on only those that the earlier ones did not need (counted by hand).

| Program | MassTransit 8 lines / names | Wolverine 7 lines / names | This library today lines / names | After API-1..API-4 (REASONED) |
|---|---|---|---|---|
| 1 event | 17 / 8 | 13 / 6 | 16 / 11 | 12 / 8 |
| 2 command | 8 / 4 | 8 / 3 | 11 / 3 | 11 / 2 |
| 3 retry, dead letter | 14 / 8 | 9 / 7 | 15 / 7, and three things it cannot say | 15 / 5, two of them possible |
| 4 EF Core with outbox | 32 / 9 | 24 / 9 | 28 / 9 | 27 / 8 |
| 5 test | 11 / 5 | 9 / 3 | 12 / 2 | 12 / 2, and the same for EF handlers with API-6 |
| Sum | 82 / 34 | 63 / 28 | 82 / 32 | 77 / 25 |

Read the counts fairly:
- Program 1 of the two others has no outbox and no inbox: a crash between commit and publish loses the event, and a repeated delivery inserts twice. Ours has both.
- Program 5 of ours needs no host and no container, but covers only `IHandle<T>`. MassTransit's harness covers every consumer in memory.
- Wolverine 7 needs one thing more that the count does not show: outside Development its host (also in a test) refuses to start without pre-generated code, and in
  Development it needs the package WolverineFx.RuntimeCompilation. MEASURED with 7.4.3: `MissingPreBuiltTypesException`, then "no IAssemblyGenerator (Roslyn) is registered".

## 2. What a MassTransit user stumbles over here

| # | Stumble | Evidence | Task |
|---|---|---|---|
| 1 | `context.Schedule` stores a message that nobody ever sends, without a word, unless somebody also calls `AddOutboxScheduleService` | MEASURED: 1 row in `outbox.scheduled_messages` still there after its time while the host ran, no warning in the log. `MessagingBuilder.cs:121-131` does not register it; only the doc comment says so (`MessageContext.cs:73`) | API-1 |
| 2 | To publish one event from an endpoint: connection, transaction, insert, commit; `IStandaloneOutbox` is not registered | MEASURED: `GetService<IStandaloneOutbox>()` is null in an `AddMessaging` host | API-1 |
| 3 | The first start fails without tables. The text is good (it names the script), but there is no call that creates them | MEASURED, text in section 3 | API-1 |
| 4 | Settings of a handler only in an attribute; nothing in code, nothing from appsettings | `HandlerAttribute.cs:7-66`, read at `HandlerEndpoints.cs:53` | API-2 |
| 5 | No `r.Ignore<ValidationException>()`: a message that can never succeed uses all its attempts | `GroupProcessor.cs:466` | API-3 |
| 6 | Retry values for the whole host only | `RabbitMqReceivers.cs:148` | API-2 |
| 7 | The queue name is written at every `Send` and again in `SendsTo` | `MessageContext.cs:69`, `RabbitMqMessagingBuilderExtensions.cs:57` | API-4 |
| 8 | A contract of a package that cannot take `[Message]` cannot be used at all | `MessagingBuilder.cs:169,175`, `OutboxWireFormats.cs:54` | API-4 |
| 9 | Publishing a message that this host does not know says "Register it with AddType<OrderPlaced>(id)", a call of the bare outbox that does not fit here | MEASURED; `NpgsqlOutboxWriter.cs:573`, `OutboxSaveChangesInterceptor.Stage.cs:48` | API-4 |
| 10 | `IConsumer<T>` and `ConsumeContext<T>` do not exist, so every consumer is rewritten | - | API-5 |
| 11 | A consumer with a `DbContext` moved to `IHandle<T>` compiles, and its `SaveChangesAsync` commits apart from the inbox marker: a repeat writes twice | documented only: `EntityFrameworkMessagingExtensions.cs:25` | API-5, API-7 |
| 12 | No harness for a handler with a transaction, EF Core, a filter, a retry or two handlers in a row | `HandlerTest.cs:68-76` refuses it | API-6 |
| 13 | No headers, correlation id or attempt number in the handler | `MessageContext.cs:24` has only `MessageId` | CORE-3 of the core area; add `Attempt` there |
| 14 | The class suffix stays in the queue name: `InvoiceOrderConsumer` gives `shop.invoice-order-consumer` | MEASURED | none: name it in the migration page |

What is already better than in both, and stays: one registration call with convention for exchanges, queues, bindings and dead-letter queues; inbox and outbox without a
choice to make; settings that are wrong fail at the start with a text that names the handler and the fix; the publisher creates its exchanges, so an early event is not refused.

## 3. Proof of the run (MEASURED, PostgreSQL 17.11 and RabbitMQ 4.4 in containers, removed after)

```
FIRST InvalidOperationException: The outbox is configured for the SingleTable layout, but its database has tables missing: outbox.outbox_messages. Create the schema before
      the host starts: run outbox.sql (in the folder sql of the package Princz.Outbox.Persistence.Npgsql) or the EF Core migrations.
Proposed.InvoiceOrderConsumer receives from queue shop.invoice-order-consumer as consumer -1109200134 with a prefetch of 16: shim.order-placed.v1.
UNKNOWN: The message type P5.OrderPlaced is not registered. Register it with AddType<OrderPlaced>(id); a derived type needs a registration of its own.
STANDALONE registered: False
RESULT invoices 10 shipments 11 (10 from the shim's event + 1); scheduled and overdue 1
BIND own prefetch is null: False, own group size is null: False          <- binding onto HandlerAttribute itself
BIND nullable: concurrency 32, retry maximum 00:05:00, prefetch is null True, group size is null True
BIND H:Bad: 'ErrorOnUnknownConfiguration' was set on the provided BinderOptions, but the following properties were not found on the instance of ...: 'Concurency'
BIND H:Wrong: Failed to convert configuration value 'many' at 'H:Wrong:Concurrency' to type 'System.Int32'.
```
- `OutboxSchema.CreateSql` ran twice on one database without an error.
- The binder writes back what a getter returns. So `section.Bind(attribute)` sets `Prefetch` to 0 and `GroupSize` to 16 as if the user had written them, and the validation
  would refuse the handler. API-2 therefore needs its own class with nullable properties.

## 4. API-1: AddMessaging is complete by itself

```csharp
builder.Services.AddMessaging(m => m
    .ForService("shop")
    .UseNpgsql(configuration.GetConnectionString("Shop")!)
    .CreateTables()                                    // optional: runs OutboxSchema.CreateSql at the start, under an advisory lock
    .UseRabbitMq(configuration.GetConnectionString("RabbitMq")!)
    .AddHandlers(typeof(Program).Assembly));

app.MapPost("/orders", async (Order order, IStandaloneOutbox outbox, CancellationToken ct) =>
{
    await outbox.PublishInNewTransactionAsync(new OrderPlaced(order.Id), ct);   // exists today, registered by AddMessaging from now on
    return Results.Accepted();
});
```
Nothing new to learn: `IStandaloneOutbox`, `AddOutboxScheduleService`, `AddOutboxWriter` and `OutboxSchema.CreateSql` exist; `AddMessaging` calls them.

## 5. API-2: settings in code and from appsettings.json

```csharp
.ConfigureHandlers(h => h.Concurrency = 4)                                          // all handlers of this host
.Configure<TakePaymentHandler>(h => { h.Concurrency = 32; h.TimeoutSeconds = 120; h.DeliveryLimit = 10; h.RetryMaximum = TimeSpan.FromMinutes(5); })
.ReadSettings(builder.Configuration.GetSection("Messaging"))
```
```json
"Messaging": {
  "HandlerDefaults": { "Concurrency": 4 },
  "Handlers": { "TakePaymentHandler": { "Concurrency": 32, "TimeoutSeconds": 120 } },
  "RabbitMq": { "MaxMessageBytes": 1048576 }
}
```
Later wins: library default, `ConfigureHandlers`, `HandlerDefaults`, `[Handler]`, `Configure<T>`, `Handlers:<class>`. The key is the class name; the full name when two classes share it.

| Setting | Attribute | Code | appsettings | Why |
|---|---|---|---|---|
| Concurrency, Prefetch, GroupSize, TimeoutSeconds | yes | yes | yes | depends on the machine |
| DeliveryLimit, RetryMinimum, RetryMaximum for one handler | no | yes | yes | fixed arguments of the queue: a change needs a new queue, and the start says so |
| Queue, ConsumerId, IsolationLevel | yes | no | no | identity and correctness: another value for one environment leaves messages in the old queue or handles them twice. Two environments on one broker differ by `ForService` or the vhost |

Start line, one for each endpoint, and one for the host:
```
shop.take-payment-handler <- TakePaymentHandler: payment.take-payment.v1. Concurrency 32 (configuration), prefetch 512, groups of 16, timeout 120 s (code), 5 attempts after 1 s to 30 s, then shop.take-payment-handler.dead-letters.
This host sends payment.take-payment.v1 to payment.take-payment, orders.placed.v1 to its subscribers. Faults: sent. Scheduled messages: moved here.
```
Errors:
```
Messaging:Handlers:TakePaymnt names no handler of this host. Its handlers: ShipOrder, TakePaymentHandler.
Messaging:Handlers:TakePaymentHandler: 'Concurency' is no setting of a handler. Settings: Concurrency, Prefetch, GroupSize, TimeoutSeconds, DeliveryLimit, RetryMinimum, RetryMaximum.
Messaging:Handlers:TakePaymentHandler:Concurrency = 0 must be from 1 to 1000.
```

## 6. API-3: failures that no retry can repair

```csharp
.DeadLetterOn<ValidationException>()
.DeadLetterOn<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation)
```
Asked only after a handler failed: one more condition at `GroupProcessor.cs:466`. `Faulted<T>` is sent as at the last attempt. An outage of PostgreSQL is decided before and never gets here.

## 7. API-4: names and queues of message types

```csharp
.AddMessage<OrderPlaced>("orders.placed.v1")          // a contract of a package, without [Message]
.SendsTo<TakePayment>("payment.take-payment")         // once
...
context.Send(new TakePayment(order, 12.5m));          // 0 B for the routing: one options object for each type, made at the start
```
MassTransit: `EndpointConvention.Map<TakePayment>(new Uri("queue:take-payment"))` and `sender.Send(message)`. Wolverine: `opts.PublishMessage<TakePayment>().ToRabbitQueue("take-payment")`.

New text for stumble 9: "OrderPlaced is not known to this host. Call AddMessage<OrderPlaced>() or AddMessages(assembly) in AddMessaging." and, without the attribute,
"Add [Message("orders.placed.v1")] to it, or call AddMessage<OrderPlaced>("orders.placed.v1")."

## 8. API-5: MassTransit's consumer shape

Ran end to end (MEASURED: 10 messages, 10 invoices, 10 events) with no change to the library:
```csharp
public interface IConsumer<T> : IHandleInTransaction<T> where T : class
{
    Task Consume(ConsumeContext<T> context);
    ValueTask IHandleInTransaction<T>.HandleAsync(T message, TransactionContext context, CancellationToken ct) => new(Consume(new(message, context, ct)));
}
public sealed class ConsumeContext<T>(T message, TransactionContext transaction, CancellationToken ct) where T : class
{
    public T Message => message;
    public Guid? MessageId => transaction.MessageId;
    public CancellationToken CancellationToken => ct;
    public TransactionContext Transaction => transaction;
    public Task Publish<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : class { transaction.Publish(message); return Task.CompletedTask; }
    public Task Send<TCommand>(Uri destination, TCommand message, CancellationToken cancellationToken = default) where TCommand : class
    { transaction.Send(message, destination.AbsolutePath.TrimStart('/')); return Task.CompletedTask; }
}
public sealed class InvoiceOrderConsumer(P4.ShopDb db) : IConsumer<ShimPlaced>
{
    public async Task Consume(ConsumeContext<ShimPlaced> context)
    {
        db.Add(new P4.Invoice { Id = context.Message.OrderId });
        await context.Publish(new ShimInvoiced(context.Message.OrderId));
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
```
The default interface method makes each consumer an `IHandleInTransaction<T>`, so discovery, inbox, outbox and EF Core work as they are (MEASURED); filters and faults use the same path (REASONED, not run). For the real version:
`ConsumeContext<T>` is an interface (tests mock it), with `CorrelationId` and `Headers` once CORE-3 is in.

| MassTransit | Here | Difference |
|---|---|---|
| `Consume`, `Message`, `MessageId`, `CancellationToken`, `Publish`, `Send(Uri, T)` | same | `Publish` and `Send` are committed with the handler's transaction, as with MassTransit's EF outbox |
| `SaveChangesAsync` inside | allowed | the library commits afterwards |
| `IConsumer<Fault<T>>` | `IConsumer<Faulted<T>>` with `PublishFaults()` | exception type, never its text |
| `ConsumerDefinition`, retry, `Ignore` | API-2, API-3 | - |
| `RespondAsync`, request client | not there | CORE-4 |
| `GetRetryAttempt()` | not there | `Attempt`, with CORE-3 |
| Interface contracts, `Publish<T>(new { ... })` | not there | classes or records only |
| Batch, job, routing slip, state machine | not there | - |
| Throughput | one transaction for each message, 3 round trips | `IHandle<T>` groups 16; move the hot ones |

## 9. API-6: harness (changes plan item B4)

```csharp
await using var test = await MessagingTest.StartAsync(services =>
{
    services.AddDbContextPool<ShopDb>(o => o.UseNpgsql(postgres));
    services.AddMessaging(m => m.ForService("shop").UseNpgsql(postgres).CreateTables().UseTestBroker()
        .UseEntityFramework<ShopDb>().Use<TenantFilter>().AddHandlers(typeof(InvoiceOrder).Assembly));
});
var result = await test.RunAsync(new OrderPlaced(id));          // ends when no row and no delivery is left
Assert.Equal(id, Assert.Single(result.Published<OrderInvoiced>()).OrderId);
Assert.Empty(result.Faulted);                                   // at once: nothing can still come
var later = await test.RunScheduledAsync();                     // what was scheduled, as if it were due
```
`RunAsync` is a loop, not a wait: take the waiting rows of the outbox, hand each to the endpoints whose routes have its name (or to its queue), run the real `GroupProcessor`,
apply the settlement (acknowledge; reject = again with the count + 1, without a delay; last = dead letter), repeat until nothing is left. So "was not published" needs no timeout.

| | MassTransit 9 `Act` | Wolverine tracked session | This |
|---|---|---|---|
| Knows the end by | OpenTelemetry trace completed (https://masstransit.massient.com/guides/unit-testing) | envelope tracking, 5 s default timeout | the loop is empty |
| Broker | in memory | in process, or the real one | simulated, same settlement tests as the real one |
| Inbox, outbox, EF transaction | only if configured | only if configured | always, on a disposable PostgreSQL |

## 10. API-7: analyzer

| Rule | Finds | Why the start cannot |
|---|---|---|
| PMSG001 | `SaveChanges`, `SaveChangesAsync`, `ExecuteUpdate/Delete(Async)` of a `DbContext` inside a class with `IHandle<T>` | it is valid code; the harm is a second write at a repeated delivery |
| PMSG002 | `Publish`, `Send`, `Schedule` of `MessageContext`, `TransactionContext` with a type that has no `[Message]`, when the compilation has no `AddMessage<T>(name)` for it | the host knows handled types, not published ones, until the first call |

## Appendix: the programs


### 1. Publish and handle an event

MassTransit 8.5.12
```csharp
using MassTransit; using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Hosting; using Npgsql;
namespace P1;
public static class Program1
{
    public static IHost Host(string rabbit, string postgres)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(NpgsqlDataSource.Create(postgres));
        builder.Services.AddMassTransit(x =>
        {
            x.AddConsumers(typeof(ShipOrder).Assembly);
            x.UsingRabbitMq((context, cfg) =>
            {
                cfg.Host(new Uri(rabbit));
                cfg.ConfigureEndpoints(context);
            });
        });
        return builder.Build();
    }
    public static Task PlaceOrder(IBus bus, Guid order, CancellationToken ct) => bus.Publish(new OrderPlaced(order), ct);
}
public sealed record OrderPlaced(Guid OrderId);
public sealed class ShipOrder(NpgsqlDataSource db) : IConsumer<OrderPlaced>
{
    public async Task Consume(ConsumeContext<OrderPlaced> context)
    {
        await using var command = db.CreateCommand("INSERT INTO shipments (order_id) VALUES ($1)");
        command.Parameters.Add(new() { Value = context.Message.OrderId });
        await command.ExecuteNonQueryAsync(context.CancellationToken);
    }
}
```

WolverineFx 7.4.3
```csharp
using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Hosting; using Npgsql; using Wolverine; using Wolverine.RabbitMQ;
namespace P1;
public static class Program1
{
    public static IHost Host(string rabbit, string postgres)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(NpgsqlDataSource.Create(postgres));
        builder.UseWolverine(opts => opts.UseRabbitMq(new Uri(rabbit)).AutoProvision().UseConventionalRouting());
        return builder.Build();
    }
    public static ValueTask PlaceOrder(IMessageBus bus, Guid order) => bus.PublishAsync(new OrderPlaced(order));
}
public sealed record OrderPlaced(Guid OrderId);
public static class ShipOrderHandler
{
    public static async Task Handle(OrderPlaced message, NpgsqlDataSource db, CancellationToken ct)
    {
        await using var command = db.CreateCommand("INSERT INTO shipments (order_id) VALUES ($1)");
        command.Parameters.Add(new() { Value = message.OrderId });
        await command.ExecuteNonQueryAsync(ct);
    }
}
```

This library today
```csharp
using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Hosting; using Npgsql; using Princz.Messaging; using Princz.Messaging.RabbitMq; using Princz.Outbox; using Princz.Outbox.Persistence.Npgsql;
namespace P1;
public static class Program1
{
    public static IHost Host(string rabbit, string postgres)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddMessaging(m => m.ForService("shop").UseNpgsql(postgres).UseRabbitMq(rabbit).AddHandler<ShipOrder>());
        return builder.Build();
    }
    public static async Task PlaceOrder(NpgsqlDataSource db, IOutbox outbox, Guid order, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await outbox.For(connection, transaction).InsertAsync(new OrderPlaced(order), ct);
        await outbox.CommitAsync(connection, transaction, ct);
    }
}
[Message("p1.order-placed.v1")]
public sealed record OrderPlaced(Guid OrderId);
public sealed class ShipOrder : IHandle<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        context.Execute($"INSERT INTO shipments (order_id) VALUES ({message.OrderId})");
        return ValueTask.CompletedTask;
    }
}
```

### 2. Send a command to a queue

MassTransit 8.5.12
```csharp
using MassTransit; using Microsoft.Extensions.DependencyInjection;
namespace P2;
public static class Program2
{
    public static void Configure(IBusRegistrationConfigurator x)
    {
        x.AddConsumer<TakePaymentConsumer>().Endpoint(e => e.Name = "take-payment");
        EndpointConvention.Map<TakePayment>(new Uri("queue:take-payment"));
    }
    public static Task Pay(ISendEndpointProvider sender, Guid order, CancellationToken ct) => sender.Send(new TakePayment(order, 12.5m), ct);
}
public sealed record TakePayment(Guid OrderId, decimal Amount);
public sealed class TakePaymentConsumer : IConsumer<TakePayment>
{
    public Task Consume(ConsumeContext<TakePayment> context) => Task.CompletedTask;
}
```

WolverineFx 7.4.3
```csharp
using Wolverine; using Wolverine.RabbitMQ;
namespace P2;
public static class Program2
{
    public static void Configure(WolverineOptions opts)
    {
        opts.PublishMessage<TakePayment>().ToRabbitQueue("take-payment");
        opts.ListenToRabbitQueue("take-payment");
    }
    public static ValueTask Pay(IMessageBus bus, Guid order) => bus.SendAsync(new TakePayment(order, 12.5m));
}
public sealed record TakePayment(Guid OrderId, decimal Amount);
public static class TakePaymentHandler
{
    public static void Handle(TakePayment message) { }
}
```

This library today
```csharp
using Princz.Messaging; using Princz.Messaging.RabbitMq; using Princz.Outbox;
namespace P2;
public static class Program2
{
    public static void Configure(MessagingBuilder m) => m.AddHandler<TakePaymentHandler>().AddHandler<PayForOrder>().SendsTo("take-payment");
}
[Message("p2.take-payment.v1")]
public sealed record TakePayment(Guid OrderId, decimal Amount);
[Handler(Queue = "take-payment")]
public sealed class TakePaymentHandler : IHandle<TakePayment>
{
    public ValueTask HandleAsync(TakePayment message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
}
public sealed class PayForOrder : IHandle<P1.OrderPlaced>
{
    public ValueTask HandleAsync(P1.OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        context.Send(new TakePayment(message.OrderId, 12.5m), "take-payment");
        return ValueTask.CompletedTask;
    }
}
```

### 3. Retry and dead letter

MassTransit 8.5.12
```csharp
using MassTransit; using System.ComponentModel.DataAnnotations;
namespace P3;
public static class Program3
{
    public static void Configure(IBusRegistrationConfigurator x) => x.AddConsumer<ChargeConsumer, ChargeDefinition>();
}
public sealed class ChargeDefinition : ConsumerDefinition<ChargeConsumer>
{
    public ChargeDefinition() => ConcurrentMessageLimit = 4;
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpoint, IConsumerConfigurator<ChargeConsumer> consumer, IRegistrationContext context)
    {
        endpoint.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));
        endpoint.UseMessageRetry(r =>
        {
            r.Exponential(5, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            r.Ignore<ValidationException>();
        });
    }
}
public sealed record Charge(Guid OrderId);
public sealed class ChargeConsumer : IConsumer<Charge>
{
    public Task Consume(ConsumeContext<Charge> context) => throw new ValidationException("no amount");
}
public sealed class ChargeFailed : IConsumer<Fault<Charge>>
{
    public Task Consume(ConsumeContext<Fault<Charge>> context) => Console.Out.WriteLineAsync(context.Message.Exceptions[0].Message);
}
```

WolverineFx 7.4.3
```csharp
using System.ComponentModel.DataAnnotations; using JasperFx.Core; using Wolverine; using Wolverine.ErrorHandling;
namespace P3;
public static class Program3
{
    public static void Configure(WolverineOptions opts)
    {
        opts.OnException<ValidationException>().MoveToErrorQueue();
        opts.OnAnyException().RetryWithCooldown(1.Seconds(), 5.Seconds(), 30.Seconds()).Then.ScheduleRetry(1.Minutes(), 5.Minutes());
        opts.PublishFaultEvents();
    }
}
public sealed record Charge(Guid OrderId);
public static class ChargeHandler
{
    public static void Handle(Charge message) => throw new ValidationException("no amount");
    public static void Handle(Fault<Charge> fault) => Console.WriteLine(fault.Exception.Message);
}
```

This library today
```csharp
using System.ComponentModel.DataAnnotations; using Princz.Messaging; using Princz.Messaging.RabbitMq; using Princz.Outbox;
namespace P3;
public static class Program3
{
    public static void Configure(MessagingBuilder m, string rabbit) => m.PublishFaults().AddHandler<ChargeHandler>().AddHandler<ChargeFailed>()
        .UseRabbitMq(new Uri(rabbit), o =>
        {
            o.DeliveryLimit = 5;
            o.RetryMinimum = TimeSpan.FromSeconds(1);
            o.RetryMaximum = TimeSpan.FromSeconds(30);
        });
}
[Message("p3.charge.v1")]
public sealed record Charge(Guid OrderId);
[Handler(Concurrency = 4)]
public sealed class ChargeHandler : IHandle<Charge>
{
    public ValueTask HandleAsync(Charge message, MessageContext context, CancellationToken ct) => throw new ValidationException("no amount");
}
public sealed class ChargeFailed : IHandle<Faulted<Charge>>
{
    public ValueTask HandleAsync(Faulted<Charge> message, MessageContext context, CancellationToken ct)
    {
        Console.WriteLine($"{message.Queue} {message.Attempts}");
        return ValueTask.CompletedTask;
    }
}
```

### 4. EF Core with outbox

MassTransit 8.5.12
```csharp
using MassTransit; using Microsoft.EntityFrameworkCore; using Microsoft.Extensions.DependencyInjection;
namespace P4;
public static class Program4
{
    public static void Configure(IServiceCollection services, string rabbit, string postgres)
    {
        services.AddDbContext<ShopDb>(o => o.UseNpgsql(postgres));
        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<ShopDb>(o =>
            {
                o.UsePostgres();
                o.UseBusOutbox();
            });
            x.AddConfigureEndpointsCallback((context, name, cfg) => cfg.UseEntityFrameworkOutbox<ShopDb>(context));
            x.AddConsumer<InvoiceOrder>();
            x.UsingRabbitMq((context, cfg) =>
            {
                cfg.Host(new Uri(rabbit));
                cfg.ConfigureEndpoints(context);
            });
        });
    }
    public static async Task PlaceOrder(ShopDb db, IPublishEndpoint publish, Guid order, CancellationToken ct)
    {
        db.Add(new Order { Id = order });
        await publish.Publish(new OrderPlaced(order), ct);
        await db.SaveChangesAsync(ct);
    }
}
public sealed record OrderPlaced(Guid OrderId);
public sealed record OrderInvoiced(Guid OrderId);
public sealed class InvoiceOrder(ShopDb db) : IConsumer<OrderPlaced>
{
    public async Task Consume(ConsumeContext<OrderPlaced> context)
    {
        db.Add(new Invoice { Id = context.Message.OrderId });
        await context.Publish(new OrderInvoiced(context.Message.OrderId));
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
public sealed class Order { public Guid Id { get; set; } }
public sealed class Invoice { public Guid Id { get; set; } }
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.AddInboxStateEntity();
        model.AddOutboxMessageEntity();
        model.AddOutboxStateEntity();
    }
}
```

WolverineFx 7.4.3
```csharp
using Microsoft.EntityFrameworkCore; using Wolverine; using Wolverine.EntityFrameworkCore; using Wolverine.Postgresql; using Wolverine.RabbitMQ;
namespace P4;
public static class Program4
{
    public static void Configure(WolverineOptions opts, string rabbit, string postgres)
    {
        opts.Services.AddDbContextWithWolverineIntegration<ShopDb>(o => o.UseNpgsql(postgres));
        opts.PersistMessagesWithPostgresql(postgres);
        opts.UseEntityFrameworkCoreTransactions();
        opts.Policies.AutoApplyTransactions();
        opts.Policies.UseDurableInboxOnAllListeners();
        opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
        opts.UseRabbitMq(new Uri(rabbit)).AutoProvision().UseConventionalRouting();
    }
    public static async Task PlaceOrder(IDbContextOutbox<ShopDb> outbox, Guid order, CancellationToken ct)
    {
        outbox.DbContext.Add(new Order { Id = order });
        await outbox.PublishAsync(new OrderPlaced(order));
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
public sealed record OrderPlaced(Guid OrderId);
public sealed record OrderInvoiced(Guid OrderId);
public static class InvoiceOrderHandler
{
    public static OrderInvoiced Handle(OrderPlaced message, ShopDb db)
    {
        db.Add(new Invoice { Id = message.OrderId });
        return new(message.OrderId);
    }
}
public sealed class Order { public Guid Id { get; set; } }
public sealed class Invoice { public Guid Id { get; set; } }
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
}
```

This library today
```csharp
using Microsoft.EntityFrameworkCore; using Microsoft.Extensions.DependencyInjection; using Princz.Messaging; using Princz.Messaging.RabbitMq; using Princz.Outbox; using Princz.Outbox.Persistence.EFCore; using Princz.Outbox.Persistence.Npgsql;
namespace P4;
public static class Program4
{
    public static void Configure(IServiceCollection services, string rabbit, string postgres)
    {
        services.AddDbContext<ShopDb>((sp, o) => o.UseNpgsql(postgres).UseOutbox(sp));
        services.AddOutboxWriter();
        services.AddMessaging(m => m.ForService("shop").UseNpgsql(postgres).UseEntityFramework<ShopDb>().UseRabbitMq(rabbit).AddHandler<InvoiceOrder>().AddMessage<OrderInvoiced>());
    }
    public static async Task PlaceOrder(ShopDb db, IOutbox outbox, Guid order, CancellationToken ct)
    {
        db.Add(new Order { Id = order });
        outbox.For(db).Stage(new OrderPlaced(order));
        await db.SaveChangesAsync(ct);
    }
}
[Message("p4.order-placed.v1")]
public sealed record OrderPlaced(Guid OrderId);
[Message("p4.order-invoiced.v1")]
public sealed record OrderInvoiced(Guid OrderId);
public sealed class InvoiceOrder(ShopDb db) : IHandleInTransaction<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, TransactionContext context, CancellationToken ct)
    {
        db.Add(new Invoice { Id = message.OrderId });
        context.Publish(new OrderInvoiced(message.OrderId));
        return ValueTask.CompletedTask;
    }
}
public sealed class Order { public Guid Id { get; set; } }
public sealed class Invoice { public Guid Id { get; set; } }
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options), IOutboxDbContext
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<OutboxMessageEntity> OutboxMessages { get; set; }
    public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; }
    public DbSet<InboxMessageEntity> InboxMessages { get; set; }
    protected override void OnModelCreating(ModelBuilder model) => model.AddOutboxEntities();
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration) => configuration.AddOutboxConventions();
}
```

### 5. Test a handler

MassTransit 8.5.12
```csharp
using MassTransit; using MassTransit.Testing; using Microsoft.Extensions.DependencyInjection;
namespace P5;
public static class Program5
{
    public static async Task Test()
    {
        await using var provider = new ServiceCollection().AddMassTransitTestHarness(x => x.AddConsumer<InvoiceOrder>()).BuildServiceProvider(true);
        var harness = await provider.StartTestHarness();
        await harness.Bus.Publish(new OrderPlaced(Guid.NewGuid()));
        if (!await harness.Consumed.Any<OrderPlaced>()) throw new InvalidOperationException();
        if (!await harness.Published.Any<OrderInvoiced>()) throw new InvalidOperationException();
    }
}
public sealed record OrderPlaced(Guid OrderId);
public sealed record OrderInvoiced(Guid OrderId);
public sealed class InvoiceOrder : IConsumer<OrderPlaced>
{
    public Task Consume(ConsumeContext<OrderPlaced> context) => context.Publish(new OrderInvoiced(context.Message.OrderId));
}
```

WolverineFx 7.4.3
```csharp
using Microsoft.Extensions.Hosting; using Wolverine; using Wolverine.Tracking;
namespace P5;
public static class Program5
{
    public static async Task Test()
    {
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(InvoiceOrderHandler))).StartAsync();
        var session = await host.InvokeMessageAndWaitAsync(new OrderPlaced(Guid.NewGuid()));
        _ = session.Sent.SingleMessage<OrderInvoiced>();
    }
}
public sealed record OrderPlaced(Guid OrderId);
public sealed record OrderInvoiced(Guid OrderId);
public static class InvoiceOrderHandler
{
    public static OrderInvoiced Handle(OrderPlaced message) => new(message.OrderId);
    public static void Handle(OrderInvoiced message) { }
}
```

This library today
```csharp
using Princz.Messaging; using Princz.Messaging.Testing; using Princz.Outbox;
namespace P5;
public static class Program5
{
    public static async Task Test()
    {
        var result = await new HandlerTest().RunAsync(new InvoiceOrder(), new OrderPlaced(Guid.NewGuid()));
        if (result.Events.Single().Type != typeof(OrderInvoiced)) throw new InvalidOperationException();
    }
}
[Message("p5.order-placed.v1")]
public sealed record OrderPlaced(Guid OrderId);
[Message("p5.order-invoiced.v1")]
public sealed record OrderInvoiced(Guid OrderId);
public sealed class InvoiceOrder : IHandle<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        context.Publish(new OrderInvoiced(message.OrderId));
        return ValueTask.CompletedTask;
    }
}
```
