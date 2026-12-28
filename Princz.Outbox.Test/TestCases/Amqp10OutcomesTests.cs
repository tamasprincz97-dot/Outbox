using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.AMQP.Client;
using RabbitMQ.AMQP.Client.Impl;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The outcome table of the AMQP 1.0 publisher, row by row. No broker.</summary>
public sealed class Amqp10OutcomesTests
{
    /// <summary>What the broker answered for a message: the client gives every such rejection with an error an exception too.</summary>
    private static PublishOutcome Rejected(string? code, string? description = "d", string? by = null, string? reason = null) =>
        new(OutcomeState.Rejected, code is null ? null : new Error(code, description),
            code is null ? null : new AmqpMessageRejectedException("rejected", by, reason));

    /// <summary>What the client reports when it did not send: the link's old error, and no exception.</summary>
    private static PublishOutcome Refused(string code) => new(OutcomeState.Rejected, new Error(code, "d"));

    public static TheoryData<PublishOutcome, bool, bool, bool, OutboxPublishStatus, bool> Cases => new()
    {
        //  outcome                                                                 alone  open   only   status                           linkDead
        { new PublishOutcome(OutcomeState.Accepted, null),                          false, true,  true,  OutboxPublishStatus.Published,   false },
        // The broker took it; a connection that dropped since then does not change that.
        { new PublishOutcome(OutcomeState.Accepted, null),                          false, false, true,  OutboxPublishStatus.Published,   false },
        // No queue took it (W7).
        { new PublishOutcome(OutcomeState.Released, null),                          false, true,  true,  OutboxPublishStatus.Failed,      false },
        // Released by the close of a link whose connection went down or was replaced: nothing to charge.
        { new PublishOutcome(OutcomeState.Released, null),                          false, false, true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:resource-limit-exceeded", by: "q", reason: "maxlen"),      false, true,  true,  OutboxPublishStatus.Failed,      false },
        { Rejected("amqp:resource-limit-exceeded", by: "q", reason: "unavailable"), false, true,  true,  OutboxPublishStatus.Unavailable, false },
        { Rejected("amqp:internal-error"),                                          false, false, true,  OutboxPublishStatus.Outage,      false },
        // The broker's answer about the size is the message's own, also when another send closed the connection meanwhile.
        { Rejected("amqp:link:message-size-exceeded"),                              false, false, true,  OutboxPublishStatus.Interrupted, true  },
        { Rejected("amqp:link:message-size-exceeded"),                              true,  false, true,  OutboxPublishStatus.Rejected,    true  },
        { Rejected("amqp:link:detach-forced"),                                      true,  false, true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:link:message-size-exceeded"),                              false, true,  true,  OutboxPublishStatus.Interrupted, true  },
        { Rejected("amqp:link:message-size-exceeded"),                              true,  true,  true,  OutboxPublishStatus.Rejected,    true  },
        { Rejected("amqp:link:detach-forced"),                                      false, true,  true,  OutboxPublishStatus.Interrupted, true  },
        { Rejected("amqp:link:detach-forced"),                                      true,  true,  true,  OutboxPublishStatus.Failed,      true  },
        // The target is gone: an outage for a publisher with that one target, and this target's own trouble otherwise.
        { Rejected("amqp:not-found"),                                               false, true,  true,  OutboxPublishStatus.Outage,      true  },
        { Rejected("amqp:not-found"),                                               false, true,  false, OutboxPublishStatus.Unavailable, true  },
        { Rejected("amqp:unauthorized-access"),                                     true,  true,  true,  OutboxPublishStatus.Outage,      true  },
        { Rejected("amqp:unauthorized-access"),                                     true,  true,  false, OutboxPublishStatus.Unavailable, true  },
        { Rejected("amqp:resource-deleted"),                                        false, true,  true,  OutboxPublishStatus.Outage,      true  },
        { Rejected("amqp:resource-deleted"),                                        false, true,  false, OutboxPublishStatus.Unavailable, true  },
        { Refused("amqp:resource-deleted"),                                         false, true,  true,  OutboxPublishStatus.Outage,      true  },
        // The client did not send, so the error is not the message's: never Failed or Rejected, and the link is replaced.
        { Refused("amqp:illegal-state"),                                            false, true,  true,  OutboxPublishStatus.Interrupted, true  },
        { Refused("amqp:illegal-state"),                                            true,  true,  true,  OutboxPublishStatus.Unavailable, true  },
        { Refused("amqp:precondition-failed"),                                      false, true,  false, OutboxPublishStatus.Interrupted, true  },
        { Refused("amqp:link:message-size-exceeded"),                               true,  true,  true,  OutboxPublishStatus.Unavailable, true  },
        { Refused("amqp:link:message-size-exceeded"),                               true,  false, true,  OutboxPublishStatus.Outage,      false },
        { Refused("amqp:illegal-state"),                                            false, false, true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:internal-error"),                                          false, true,  true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:connection:forced"),                                       false, true,  true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:precondition-failed"),                                     false, true,  true,  OutboxPublishStatus.Failed,      false },
        { Rejected(null),                                                           false, true,  true,  OutboxPublishStatus.Failed,      false },
    };

    [Theory, MemberData(nameof(Cases))]
    public void Outcome_IsClassified(PublishOutcome outcome, bool alone, bool open, bool onlyTarget, OutboxPublishStatus status, bool linkDead)
    {
        var result = Amqp10Outcomes.Classify(outcome, alone, open, onlyTarget, queueFullRetryDelay: null, out var dead);

        Assert.Equal(status, result.Status);
        Assert.Equal(linkDead, dead);
    }

    /// <summary>
    /// A release on an open link means that no queue took the message: its failure (W7) with one destination or several, and
    /// published for a type with AllowNoSubscribers. A target that is gone is a missing destination only with several.
    /// </summary>
    [Fact]
    public void ARelease_IsFailed_UnlessNoSubscribersAreAllowed_AndAGoneTarget_IsMissingOnlyWithSeveralDestinations()
    {
        var released = new PublishOutcome(OutcomeState.Released, null);
        foreach (var only in new[] { true, false })
        {
            var result = Amqp10Outcomes.Classify(released, false, open: true, onlyTarget: only, null, out _);
            Assert.Equal((OutboxPublishStatus.Failed, false), (result.Status, result.DestinationMissing));
            Assert.Equal(OutboxPublishStatus.Published,
                Amqp10Outcomes.Classify(released, false, open: true, onlyTarget: only, null, out _, noSubscribersAllowed: true).Status);
        }
        // A link that closed releases what it held: the connection's trouble, also for an exempt type.
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.Classify(released, false, open: false, onlyTarget: false, null, out _, noSubscribersAllowed: true).Status);

        var gone = Amqp10Outcomes.Classify(Rejected("amqp:not-found"), false, open: true, onlyTarget: false, null, out _, noSubscribersAllowed: true);
        Assert.Equal((OutboxPublishStatus.Unavailable, true), (gone.Status, gone.DestinationMissing));
        Assert.True(Amqp10Outcomes.TargetGone("gone", onlyTarget: false).DestinationMissing);
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.TargetGone("gone", onlyTarget: true).Status);
    }

    /// <summary>A message alone sent beside a send that passed its deadline: a link error may be that send's.</summary>
    [Theory]
    [InlineData("amqp:link:message-size-exceeded", true, OutboxPublishStatus.Outage)]
    [InlineData("amqp:link:detach-forced", true, OutboxPublishStatus.Outage)]
    [InlineData("amqp:link:message-size-exceeded", false, OutboxPublishStatus.Interrupted)]
    [InlineData("amqp:precondition-failed", true, OutboxPublishStatus.Failed)]
    public void ALinkError_OfAMessageAloneBesideAnAbandonedSend_IsNotItsOwn(string code, bool alone, OutboxPublishStatus status)
    {
        var result = Amqp10Outcomes.Classify(Rejected(code), alone, open: true, onlyTarget: true, null, out var dead, abandonedBeside: true);

        Assert.Equal(status, result.Status);
        Assert.Equal(code.StartsWith("amqp:link:", StringComparison.Ordinal), dead);
    }

    [Fact]
    public void AFullQueue_NamesTheQueueAndTheReason_AndCarriesTheConfiguredDelay()
    {
        var result = Amqp10Outcomes.Classify(Rejected("amqp:resource-limit-exceeded", by: "orders", reason: "maxlen"), false, true, true,
            TimeSpan.FromSeconds(30), out _);

        Assert.Equal("Queue 'orders' is full (maxlen).", result.Error);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
    }

    [Fact]
    public void AnUnavailableQueue_IsNamed() =>
        Assert.Equal("Queue 'orders' is unavailable.",
            Amqp10Outcomes.Classify(Rejected("amqp:resource-limit-exceeded", by: "orders", reason: "unavailable"), false, true, true, null, out _).Error);

    [Fact]
    public void AReleasedMessage_SaysItWasReleasedAsUnroutable() =>
        Assert.Equal("The message was released: no queue is bound for it, or its link was closed before the broker answered.",
            Amqp10Outcomes.Classify(new PublishOutcome(OutcomeState.Released, null), false, true, true, null, out _).Error);

    [Fact]
    public void ARejection_CarriesTheBrokersCodeAndDescription()
    {
        Assert.Equal("amqp:precondition-failed: no such thing",
            Amqp10Outcomes.Classify(Rejected("amqp:precondition-failed", "no such thing"), false, true, true, null, out _).Error);
        Assert.Equal("amqp:link:message-size-exceeded: too big",
            Amqp10Outcomes.Classify(Rejected("amqp:link:message-size-exceeded", "too big"), alone: true, true, true, null, out _).Error);
        Assert.Equal("The broker rejected the message.", Amqp10Outcomes.Classify(Rejected(null), false, true, true, null, out _).Error);
    }

    [Fact]
    public void ALongBrokerDescription_IsCutToTheStoredLength()
    {
        var result = Amqp10Outcomes.Classify(Rejected("amqp:precondition-failed", new string('x', 5000)), false, true, true, null, out _);

        Assert.Equal(OutboxErrorText.MaxLength, result.Error!.Length);
    }

    [Fact]
    public void Exceptions_AreAnOutageWhenNothingIsOpen_AndTheMessagesOtherwise()
    {
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.Classify(new AmqpNotOpenException("Resource is reconnecting"), open: true).Status);
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.Classify(new InvalidOperationException("x"), open: false).Status);
        Assert.Equal(OutboxPublishStatus.Failed, Amqp10Outcomes.Classify(new InvalidOperationException("x"), open: true).Status);
    }

    /// <summary>
    /// A failed open replaces the connection only when nothing names a fault of the link itself: the text RabbitMQ 4.4
    /// gave for an open on a session it had ended (no condition code) does; a refused attach with a code does not.
    /// </summary>
    [Theory]
    [InlineData("Failed to create sender link, Amqp.AmqpException: message size (16905698 bytes) > maximum message size (16777216 bytes)", true)]
    [InlineData("Failed to create sender link, Amqp.AmqpException: amqp:resource-limit-exceeded: too many links", false)]
    [InlineData("Failed to create sender link, Amqp.AmqpException: amqp:precondition-failed: x", false)]
    [InlineData("Failed to create sender link, Amqp.AmqpException: amqp:invalid-field: x", false)]
    [InlineData("Failed to create sender link, Amqp.AmqpException: amqp:not-allowed: x", false)]
    [InlineData("Failed to create sender link, Amqp.AmqpException: amqp:not-found: no exchange", false)]
    public void AFailedOpen_ReplacesTheConnection_OnlyWhenNoLinkFaultIsNamed(string text, bool replaces) =>
        Assert.Equal(replaces, Amqp10Outcomes.MayMeanTheSessionEnded(text));
}
