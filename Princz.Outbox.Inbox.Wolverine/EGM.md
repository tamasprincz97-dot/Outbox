# Princz.Outbox.Inbox.Wolverine

## Overview
This project is the NuGet package that puts the inbox of this library around Wolverine message handlers, over EF Core. It
covers consuming only. Publishing through Wolverine is in
[Princz.Outbox.Transport.Wolverine](../Princz.Outbox.Transport.Wolverine/EGM.md), which this package does not reference.

Wolverine generates the code of each handler from a list of frames. `InboxHandlerPolicy` changes that list while the host
starts: it puts the frame that opens the transaction and the claim in front, and a check before and after the save.

## Interface
- `UseHandlerInbox<TDbContext>(consumerId)` on `WolverineOptions` is the only call a host needs.
  [WolverineInboxExtensions.cs:UseHandlerInbox]
- `InboxClaim<TDbContext>` is public only because generated code calls it. [InboxClaim.cs:BeforeAsync]
- The package dependencies are `WolverineFx` and `WolverineFx.EntityFrameworkCore`, with one version range that
  `Directory.Packages.props` sets. [Princz.Outbox.Inbox.Wolverine.csproj:PackageReference]
- The only project dependency is [Princz.Outbox.Persistence.EFCore](../Princz.Outbox.Persistence.EFCore/EGM.md).
  [Princz.Outbox.Inbox.Wolverine.csproj:ProjectReference]

## Invariants
- The marker, the changes of the handler and its staged events commit in Wolverine's transaction, or none of them does.
  The transaction and the claim come before all middleware of the chain. [InboxHandlerPolicy.cs:AddClaim]
- Wolverine applies attributes and `Configure(HandlerChain)` only when it generates the code. The policy makes it apply them
  first, after all policies, so the order of the host's calls does not matter. [InboxHandlerPolicy.cs:ApplyCustomizations]
- The save runs only in the transaction that holds the marker. A handler that ended it makes the delivery fail before the
  save, which would store the effect alone. [InboxClaim.cs:BeforeSave]
- The name of a generated class contains the consumer number and the context, so code that was generated in advance without
  this inbox is not found. Change the name also when the frames change. [InboxHandlerPolicy.cs:SetTypeName]
- The package uses internal members of Wolverine by name. When a version renames one, the start fails and no message is
  handled without a marker. [InboxHandlerPolicy.cs:UnsafeAccessor], [InboxHandlerPolicy.cs:EnrollDbContextInTransaction]
- A handler that the inbox cannot protect fails the start of the host, and the message says how to change it.
  [InboxHandlerPolicy.cs:Refuse]
- PostgreSQL answers the commit of an aborted transaction with a rollback, and Npgsql reports a success. The check before
  the commit makes such a delivery fail. [InboxClaim.cs:AfterAsync]
- A message without a usable id fails before the handler runs. Where the message has none, Wolverine makes one up, so the
  listener maps each message twice and marks an id that differs. The mark holds that id: an id that Wolverine later takes
  from the message or its place in the broker differs from the mark and is good. The mark must stay on the envelope, because
  Wolverine keeps the made-up id when it sends the message again. [GeneratedIdPolicy.cs:Header]
- The assembly must not reference a transport or a broker client. A test enforces this.
  [Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs:InboxWolverine_ReferencesWolverineAndEfCore_ButNoTransport]
- The code uses internal types of `Princz.Outbox` and `Princz.Outbox.Persistence.EFCore`, so both must keep this assembly
  in their friend lists. [Princz.Outbox/Global.cs:Princz.Outbox.Inbox.Wolverine]

## Side Effects
- Each delivery inserts one row into the inbox table of the context's database, and a duplicate inserts none.
  [InboxClaim.cs:TryClaimInboxAsync]
- The package counts `inbox.messages_processed` when the claim succeeds, before the handler runs and before the commit, and
  `inbox.duplicates_detected` for a skipped delivery. It does not record the age and the duration that `InboxProcessor`
  records. [InboxClaim.cs:InboxMessagesProcessed]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~WolverineInbox|FullyQualifiedName~PackageBoundaryTests"`
  from the repository root. It needs Docker (Testcontainers).
- Repeat these tests before you raise the version of Wolverine.
