namespace Princz.Outbox;

/// <summary>The outcomes recorded during a drain, including those committed before an error.</summary>
internal readonly record struct OutboxDrainResult(OutboxDispatchResult Result, bool MayHaveMore, Exception? Error);
