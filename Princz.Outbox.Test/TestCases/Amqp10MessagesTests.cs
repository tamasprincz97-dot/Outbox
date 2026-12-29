using Amqp.Framing;
using Amqp.Types;
using Princz.Outbox.Test.TestUtils;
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

    [Theory]
    [InlineData(RabbitMqAmqp10IdFormat.Text)]
    [InlineData(RabbitMqAmqp10IdFormat.Uuid)]
    public void Create_WithAnOutsideId_SendsIt_WithTheCreationTimeOfTheRow(RabbitMqAmqp10IdFormat idFormat)
    {
        var row = new OutboxStoredMessage(OutboxMessageIds.New(), 9305, new byte[] { 1 }, 0, OutboxContentFormat.Json, OutboxContentEncoding.None);
        var outside = Guid.NewGuid();
        Properties PropertiesOf(OutboxStoredMessage message) =>
            Amqp10Messages.Create(message, fixedContentType: null, serializer: null, "9305", idFormat, deliverAtUnixMilliseconds: null).NativeMessage.Properties;

        var (with, without) = (PropertiesOf(row.WithOutsideId(outside)), PropertiesOf(row));

        Assert.Equal((outside.ToString("D"), row.Id.ToString("D")), (with.GetMessageId().ToString(), without.GetMessageId().ToString()));
        Assert.Equal(without.GetMessageId().GetType(), with.GetMessageId().GetType());
        Assert.Equal(without.CreationTime, with.CreationTime);
    }

    [Fact]
    public void Create_WithHeaders_SendsThemTyped_AndTheLibrarysOwnWin()
    {
        var row = new OutboxStoredMessage(OutboxMessageIds.New(), 9306, new byte[] { 1 }, 0, OutboxContentFormat.Json, OutboxContentEncoding.None,
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray());
        ApplicationProperties? Sent(OutboxStoredMessage message) => Amqp10Messages.Create(message, fixedContentType: null, serializer: null, "9306",
            RabbitMqAmqp10IdFormat.Text, deliverAtUnixMilliseconds: null).NativeMessage.ApplicationProperties;

        var sent = Sent(row.WithMetadata("""{"v":2,"headers":{"flag":false,"ratio":2.0,"size":7,"tenant":"north","traceparent":"forged"}}"""))!;

        Assert.Equal(["False", 2.0, 7L, "north", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"],
            new[] { "flag", "ratio", "size", "tenant", "traceparent" }.Select(name => sent[name]));
        Assert.Single(Sent(row)!.Map);
        Assert.Null(Sent(row with { TraceParent = default }));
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

    /// <summary>The first 48 bits of an id can name a time past the last DateTime; such a row goes out without a creation time.</summary>
    [Theory]
    [InlineData(253_402_300_799_999, true)] // 9999-12-31T23:59:59.999Z
    [InlineData(253_402_300_800_000, false)]
    [InlineData(0xFFFF_FFFF_FFFF, false)]
    public void Create_SetsTheCreationTime_UpToTheLastMillisecondADateTimeHolds(long unixMilliseconds, bool expected)
    {
        var hex = unixMilliseconds.ToString("x12", System.Globalization.CultureInfo.InvariantCulture);
        var id = new Guid($"{hex[..8]}-{hex[8..]}-7000-8000-000000000001");

        var properties = Amqp10Messages.Create(new OutboxStoredMessage(id, 9304, new byte[] { 1 }, 0, OutboxContentFormat.Json, OutboxContentEncoding.None),
            fixedContentType: null, serializer: null, "9304", RabbitMqAmqp10IdFormat.Text, deliverAtUnixMilliseconds: null).NativeMessage.Properties;

        Assert.Equal(unixMilliseconds, OutboxMessageIds.GetUnixMilliseconds(id));
        // The client reads a creation time that was never set as DateTime.MinValue.
        Assert.Equal(expected ? DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime : DateTime.MinValue, properties.CreationTime);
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
