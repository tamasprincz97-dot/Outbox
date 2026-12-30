using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Outbox.FrameworkComparison;

public partial class AppDb
{
    partial void AddFrameworkTables(ModelBuilder model)
    {
        model.AddInboxStateEntity();
        model.AddOutboxMessageEntity();
        model.AddOutboxStateEntity();
    }
}
