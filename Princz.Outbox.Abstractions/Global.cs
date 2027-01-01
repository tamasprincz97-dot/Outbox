using System.Runtime.CompilerServices;

// The packages of this repository are built, versioned and released together, so they may use each other's internals.
[assembly: InternalsVisibleTo("Princz.Outbox")]
[assembly: InternalsVisibleTo("Princz.Outbox.Persistence.Npgsql")]
[assembly: InternalsVisibleTo("Princz.Outbox.Persistence.EFCore")]
[assembly: InternalsVisibleTo("Princz.Outbox.Compression.Zstd")]
[assembly: InternalsVisibleTo("Princz.Messaging")]
[assembly: InternalsVisibleTo("Princz.Messaging.RabbitMq")]
[assembly: InternalsVisibleTo("Princz.Outbox.Test")]
