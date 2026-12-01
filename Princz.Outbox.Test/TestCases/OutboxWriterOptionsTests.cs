using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Princz.Outbox.Persistence.EFCore;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxWriterOptionsTests
{
    private sealed record WriterFirst(Guid OutboxMessageId) : IOutboxEvent;
    private sealed record WriterSecond(Guid OutboxMessageId) : IOutboxEvent;

    [Fact]
    public void DuplicateTypeRegistrationSucceedsAndConflictingTypeIdThrows()
    {
        const int typeId = 2_000_000_101;
        var services = new ServiceCollection();
        services.AddOutboxWriter(o => o.AddType<WriterFirst>(typeId).AddType<WriterFirst>(typeId));
        Assert.Equal(typeId, MessageTypeHelper.GetIdFromType<WriterFirst>());

        Assert.Throws<InvalidOperationException>(() =>
            services.AddOutboxWriter(o => o.AddType<WriterSecond>(typeId)));
    }

    [Fact]
    public void ExplicitSerializerMustAgreeWithExistingRegistration()
    {
        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
        var other = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
        var services = new ServiceCollection().AddSingleton<IOutboxSerializer>(serializer);

        Assert.Throws<InvalidOperationException>(() => services.AddOutboxWriter(o => o.Serializer = other));
        services.AddOutboxWriter(o => o.Serializer = serializer);
        using var provider = services.BuildServiceProvider();
        Assert.Same(serializer, provider.GetRequiredService<IOutboxSerializer>());
        Assert.NotNull(provider.GetRequiredService<OutboxSaveChangesInterceptor>());
    }

    [Fact]
    public void ExplicitSerializerCannotBeReplacedAfterRegistration()
    {
        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
        var services = new ServiceCollection().AddOutboxWriter(o => o.Serializer = serializer);
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions()));

        using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxSaveChangesInterceptor>());
    }

    [Theory]
    [InlineData(true, nameof(OutboxOptions.MaxIdClockSkew))]
    [InlineData(false, nameof(OutboxOptions.MaxIdAge))]
    public void WriterOnlyRegistrationValidatesIdLimits(bool invalidSkew, string option)
    {
        var services = new ServiceCollection();
        services.AddSystemTextJsonSerializer(new JsonSerializerOptions());
        services.AddOutboxWriter();
        services.Configure<OutboxOptions>(o =>
        {
            if (invalidSkew)
                o.MaxIdClockSkew = TimeSpan.FromSeconds(-1);
            else
                o.MaxIdAge = TimeSpan.Zero;
        });

        using var provider = services.BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<OutboxSaveChangesInterceptor>());
        Assert.Contains(option, error.Message);
    }
}
