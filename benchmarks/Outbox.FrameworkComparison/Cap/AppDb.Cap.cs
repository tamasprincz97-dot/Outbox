using Microsoft.EntityFrameworkCore;

namespace Outbox.FrameworkComparison;

/// <summary>The marker that a handler has to write itself with CAP. CAP's own tables are not part of the model.</summary>
public partial class AppDb
{
    public DbSet<HandledMessage> HandledMessages => Set<HandledMessage>();

    partial void AddFrameworkTables(ModelBuilder model) => model.Entity<HandledMessage>(handled =>
    {
        handled.ToTable("handled_messages");
        handled.HasKey(m => m.Id);
        handled.Property(m => m.Id).HasColumnName("id");
        handled.Property(m => m.HandledAt).HasColumnName("handled_at");
        handled.HasIndex(m => m.HandledAt);
    });
}

public sealed class HandledMessage
{
    public string Id { get; set; } = "";
    public DateTimeOffset HandledAt { get; set; }
}
