// A session's base job compiles this harness against the base commit's library (OUTBOX_GATES_BASE_ROOT). A base commit from
// before the package split of 2026-11-12 has its types in the namespaces below; a later one has them in Princz.Outbox.
// The benchmarks import both sets, and declaring the old ones here keeps those imports valid against either library.
// ponytail: four empty namespaces, delete them and the old usings once the base commit has the new namespaces.
namespace Princz.Outbox.Outbox.BackgroundService { }
namespace Princz.Outbox.Outbox.Options { }
namespace Princz.Outbox.Outbox.Storage { }
namespace Princz.Outbox.Serialization { }
