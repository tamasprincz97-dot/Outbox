using System.Runtime.CompilerServices;

// The packages of this repository are built, versioned and released together, so they may use each other's internals.
[assembly: InternalsVisibleTo("Princz.Outbox.Persistence.Npgsql")]
[assembly: InternalsVisibleTo("Princz.Outbox.Persistence.EFCore")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.RabbitMq")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.MassTransit")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.Wolverine")]
[assembly: InternalsVisibleTo("Princz.Outbox.Inbox.Wolverine")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.Kafka")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.KafkaDekaf")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.Nats")]
[assembly: InternalsVisibleTo("Princz.Outbox.Transport.RabbitMqAmqp10")]
[assembly: InternalsVisibleTo("Princz.Messaging")]
[assembly: InternalsVisibleTo("Princz.Outbox.Test")]
[assembly: InternalsVisibleTo("Outbox.Tuning")]
[assembly: InternalsVisibleTo("Outbox.EndToEnd")]
[assembly: InternalsVisibleTo("Princz.Outbox.Benchmark")]
[assembly: InternalsVisibleTo("E12.SplitLayout")]
