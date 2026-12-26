// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class RecordingSmsSenderTests : TestBase
{
    private static readonly SmsRequestDestination _First = new(20, "1001");
    private static readonly SmsRequestDestination _Second = new(1, "1001");

    [Fact]
    public async Task should_share_recipient_scripts_across_single_and_bulk_sends_in_request_order()
    {
        var sender = new RecordingSmsSender();
        using var services = new ServiceCollection()
            .AddSingleton<ISmsSender>(sender)
            .AddSingleton<IBulkSmsSender>(sender)
            .BuildServiceProvider();
        var refusal = SendSingleSmsResponse.Failed("Busy", SmsFailureKind.Transient);
        var retry = SendSingleSmsResponse.Succeeded("retry");
        var other = SendSingleSmsResponse.Failed("Invalid", SmsFailureKind.InvalidRecipient);
        sender.EnqueueResponse(new(20, "1001"), refusal);
        sender.EnqueueResponse(_First, retry);
        sender.EnqueueResponse(_Second, other);
        var properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["key"] = "value" };
        var accepted = sender.WaitForAttemptAsync(a => a.Response.Success, AbortToken);

        var result = await services.GetRequiredService<ISmsSender>().SendAsync(_Message(), AbortToken);
        result.Should().BeSameAs(refusal);
        accepted.IsCompleted.Should().BeFalse();
        var batch = await services
            .GetRequiredService<IBulkSmsSender>()
            .SendBulkAsync(
                new()
                {
                    Destinations = [_Second, _First, _First],
                    MessageId = "bulk",
                    Text = "Hello",
                    Properties = properties,
                },
                AbortToken
            );
        properties.Clear();

        batch.Results.Select(r => r.Destination).Should().Equal(_Second, _First, _First);
        batch.Results[0].Result.Should().BeSameAs(other);
        batch.Results[1].Result.Should().BeSameAs(retry);
        batch.Results[2].Result.Success.Should().BeTrue();
        sender.Attempts.Select(a => a.Response).Should().Equal(refusal, other, retry, batch.Results[2].Result);
        sender.Accepted.Select(a => a.Response).Should().Equal(retry, batch.Results[2].Result);
        var match = await accepted.Bounded();
        match.Response.Should().BeSameAs(retry);
        match.Request.MessageId.Should().Be("bulk");
        match.Request.Properties!["key"].Should().Be("value");
        (await sender.WaitForAttemptAsync(a => !a.Response.Success, AbortToken).Bounded())
            .Response.Should()
            .BeSameAs(refusal);
    }

    [Fact]
    public async Task should_cancel_pending_waits_and_forget_records_and_scripts_on_reset()
    {
        var sender = new RecordingSmsSender();
        _ = await sender.SendAsync(_Message(), AbortToken);
        var old = sender.Accepted;
        sender.EnqueueResponse(_First, SendSingleSmsResponse.Failed("Stale"));
        var pending = sender.WaitForAttemptAsync(
            a => string.Equals(a.Request.Text, "next", StringComparison.Ordinal),
            AbortToken
        );

        sender.Reset();
        sender.Attempts.Should().BeEmpty();
        sender.Accepted.Should().BeEmpty();
        old.Should().ContainSingle();
        (await sender.SendAsync(_Message("next"), AbortToken)).Success.Should().BeTrue();
        await pending.Awaiting(t => t.Bounded()).Should().ThrowAsync<OperationCanceledException>();
        sender.Attempts.Should().ContainSingle().Which.Request.Text.Should().Be("next");
    }

    [Fact]
    public async Task should_discard_a_match_when_reset_occurs_during_the_predicate()
    {
        var sender = new RecordingSmsSender();
        _ = await sender.SendAsync(_Message(), AbortToken);
        var pending = sender.WaitForAttemptAsync(
            _ =>
            {
                sender.Reset();
                return true;
            },
            AbortToken
        );

        await pending.Awaiting(t => t.Bounded()).Should().ThrowAsync<OperationCanceledException>();
        sender.Attempts.Should().BeEmpty();
    }

    [Fact]
    public async Task should_isolate_cancellation_and_predicate_errors_from_other_waiters_and_sends()
    {
        var sender = new RecordingSmsSender();
        using var source = new CancellationTokenSource();
        var cancelled = sender.WaitForAttemptAsync(_ => true, source.Token);
        var broken = sender.WaitForAttemptAsync(_ => throw new InvalidOperationException("predicate"), AbortToken);
        var matching = sender.WaitForAttemptAsync(_ => true, AbortToken);
        await source.CancelAsync();
        await cancelled.Awaiting(t => t.Bounded()).Should().ThrowAsync<OperationCanceledException>();

        var result = await sender.SendAsync(_Message(), AbortToken);
        (await matching.Bounded()).Response.Should().BeSameAs(result);
        await broken
            .Awaiting(t => t.Bounded())
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("predicate");
    }

    [Fact]
    public async Task should_honor_cancellation_even_when_history_matches()
    {
        var sender = new RecordingSmsSender();
        _ = await sender.SendAsync(_Message(), AbortToken);
        var cancelled = sender.WaitForAttemptAsync(_ => true, new CancellationToken(true));
        await cancelled.Awaiting(t => t.Bounded()).Should().ThrowAsync<OperationCanceledException>();

        using var source = new CancellationTokenSource();
        var match = sender.WaitForAttemptAsync(
            _ =>
            {
                source.Cancel();
                return true;
            },
            source.Token
        );
        await match.Awaiting(t => t.Bounded()).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reject_null_text_without_consuming_scripts(bool bulk)
    {
        var sender = new RecordingSmsSender();
        sender.EnqueueResponse(_First, SendSingleSmsResponse.Failed("refused"));
        var send = async () =>
        {
            if (bulk)
            {
                _ = await sender.SendBulkAsync(new() { Destinations = [_First], Text = null! }, AbortToken);
            }
            else
            {
                _ = await sender.SendAsync(_Message(null!), AbortToken);
            }
        };

        await send.Should().ThrowAsync<ArgumentNullException>();
        sender.Attempts.Should().BeEmpty();
        (await sender.SendAsync(_Message(), AbortToken)).Success.Should().BeFalse();
    }

    [Fact]
    public async Task should_validate_all_destinations_before_recording_a_bulk_send()
    {
        var sender = new RecordingSmsSender();
        sender.EnqueueResponse(_First, SendSingleSmsResponse.Failed("refused"));
        var send = async () =>
            await sender.SendBulkAsync(new() { Destinations = [_First, null!], Text = "body" }, AbortToken);

        await send.Should().ThrowAsync<ArgumentNullException>();
        sender.Attempts.Should().BeEmpty();
        (await sender.SendAsync(_Message(), AbortToken)).Success.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_consume_a_response_when_validation_or_cancellation_prevents_sending()
    {
        var sender = new RecordingSmsSender();
        sender.EnqueueResponse(_First, SendSingleSmsResponse.Failed("refused"));
        var invalid = async () => await sender.SendAsync(_Message(""), AbortToken);
        await invalid.Should().ThrowAsync<ArgumentException>();
        var token = new CancellationToken(true);
        var single = sender.SendAsync(_Message(), token).AsTask();
        var bulk = sender.SendBulkAsync(new() { Destinations = [_First], Text = "body" }, token).AsTask();
        await single.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        await bulk.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        single.IsCanceled.Should().BeTrue();
        bulk.IsCanceled.Should().BeTrue();
        sender.Attempts.Should().BeEmpty();
        (await sender.SendAsync(_Message(), AbortToken)).Success.Should().BeFalse();
        sender.Accepted.Should().BeEmpty();
    }

    private static SendSingleSmsRequest _Message(string text = "Hello") => new() { Destination = _First, Text = text };
}
