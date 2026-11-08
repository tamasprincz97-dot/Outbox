using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Princz.Outbox.Test")]
[assembly: InternalsVisibleTo("Princz.Outbox.CommandPool")]
[assembly: InternalsVisibleTo("Outbox.Tuning")]
[assembly: InternalsVisibleTo("Princz.Outbox.Benchmark")]

// Locals are definitely assigned by the compiler anyway; this only drops the zeroing of stackalloc scratch,
// which every stackalloc in this library fully writes before reading.
[module: SkipLocalsInit]

