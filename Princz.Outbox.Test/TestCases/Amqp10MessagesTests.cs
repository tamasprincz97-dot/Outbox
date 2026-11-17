using Amqp.Types;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.AMQP.Client.Impl;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What <see cref="Amqp10Messages"/> shares between the messages it builds. No broker is involved.</summary>
public sealed class Amqp10MessagesTests
{
    private static readonly Symbol BasicType = new("x-basic-type");
    private static readonly Symbol DeliveryTime = new("x-opt-delivery-time");

    private static AmqpMessage Create(int typeId, long? deliverAt = null) =>
        Amqp10Messages.Create(new OutboxStoredMessage(OutboxMessageIds.New(), typeId, new byte[] { 1 }, 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None), fixedContentType: null, serializer: null, OutboxWireText.TypeName(typeId),
            RabbitMqAmqp10IdFormat.Text, deliverAt);

    /// <summary>The header and the annotations of a type never change, so one object of each serves every message of the type.</summary>
    [Fact]
    public void Create_ForMessagesOfOneType_SharesTheHeaderTheAnnotationsAndTheContentType()
    {
        var first = Create(typeId: 9301).NativeMessage;
        var second = Create(typeId: 9301).NativeMessage;
        var other = Create(typeId: 9302).NativeMessage;

        Assert.Same(first.Header, second.Header);
        Assert.Same(first.MessageAnnotations, second.MessageAnnotations);
        Assert.Same(first.Properties.ContentType, second.Properties.ContentType);
        Assert.NotSame(first.Properties, second.Properties);
        Assert.Equal("9301", first.MessageAnnotations[BasicType]);
        Assert.Equal("9302", other.MessageAnnotations[BasicType]);
    }

    /// <summary>A delivery time belongs to one message: written into the shared annotations it would delay every later message of the type.</summary>
    [Fact]
    public void Create_WithADeliveryTime_GivesTheMessageItsOwnAnnotations_AndLeavesTheSharedOnesAlone()
    {
        var plainBefore = Create(typeId: 9303).NativeMessage;

        var delayed = Create(typeId: 9303, deliverAt: 1_800_000_000_000).NativeMessage;
        var plainAfter = Create(typeId: 9303).NativeMessage;

        Assert.Equal(1_800_000_000_000L, delayed.MessageAnnotations[DeliveryTime]);
        Assert.Equal("9303", delayed.MessageAnnotations[BasicType]);
        Assert.NotSame(plainBefore.MessageAnnotations, delayed.MessageAnnotations);
        Assert.Same(plainBefore.MessageAnnotations, plainAfter.MessageAnnotations);
        Assert.Null(plainAfter.MessageAnnotations[DeliveryTime]);
        Assert.Single(plainAfter.MessageAnnotations.Map);
    }

    /// <summary>Pins the switches on the stored format and encoding to <see cref="OutboxContentTypes"/>, for every value and one that is not stored.</summary>
    [Fact]
    public void ContentTypeAndEncoding_ForEveryStoredValue_AreWhatOutboxContentTypesNames()
    {
        foreach (var format in Enum.GetValues<OutboxContentFormat>().Append((OutboxContentFormat)99))
        {
            Assert.Equal(OutboxWireText.ContentType(null, null, format), Amqp10Messages.ContentType(null, null, format).ToString());
            Assert.Same(Amqp10Messages.ContentType(null, null, format), Amqp10Messages.ContentType(null, null, format));
        }
        Assert.Equal("text/plain", Amqp10Messages.ContentType("text/plain", null, OutboxContentFormat.Json).ToString());
        foreach (var encoding in Enum.GetValues<OutboxContentEncoding>().Append((OutboxContentEncoding)99))
            Assert.Equal(OutboxContentTypes.ContentEncoding(encoding), Amqp10Messages.ContentEncoding(encoding)?.ToString());
    }
}
