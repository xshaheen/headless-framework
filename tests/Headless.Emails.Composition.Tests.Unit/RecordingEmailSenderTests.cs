// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class RecordingEmailSenderTests : TestBase
{
    [Fact]
    public async Task should_record_a_refusal_and_accept_the_retry_while_another_recipient_sends()
    {
        var sender = new RecordingEmailSender();
        var refusal = SendSingleEmailResponse.Failed("Busy", EmailFailureKind.Transient, TimeSpan.FromMinutes(1));
        var retry = SendSingleEmailResponse.Succeeded("retry");
        var other = SendSingleEmailResponse.Succeeded("other");
        sender.EnqueueResponse("a@example.org", refusal);
        sender.EnqueueResponse("a@example.org", retry);
        sender.EnqueueResponse("b@example.org", other);

        var sends = await Task.WhenAll(
            Task.Run(async () => await sender.SendAsync(_Email("a@example.org"), AbortToken), AbortToken),
            Task.Run(async () => await sender.SendAsync(_Email("b@example.org"), AbortToken), AbortToken)
        );
        sends.Should().Equal(refusal, other);
        var beforeRetry = sender.Attempts;
        var accepted = sender.Accepted;
        (await sender.SendAsync(_Email("a@example.org"), AbortToken)).Should().BeSameAs(retry);

        beforeRetry.Should().HaveCount(2);
        accepted.Should().ContainSingle().Which.Response.Should().BeSameAs(other);
        sender
            .Attempts.Where(a =>
                string.Equals(
                    a.Request.Destination.ToAddresses[0].EmailAddress,
                    "a@example.org",
                    StringComparison.Ordinal
                )
            )
            .Select(a => a.Response)
            .Should()
            .Equal(refusal, retry);
        sender.Accepted.Select(a => a.Response).Should().Equal(other, retry);
        (await sender.SendAsync(_Email("a@example.org"), AbortToken)).Success.Should().BeTrue();
        sender.Attempts.Should().HaveCount(4);
        sender.Accepted.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_consume_each_distinct_address_once_even_after_the_first_refusal()
    {
        var sender = new RecordingEmailSender();
        var first = SendSingleEmailResponse.Failed("Cc refused");
        var second = SendSingleEmailResponse.Failed("Bcc refused");
        var next = SendSingleEmailResponse.Succeeded("first scripted success");
        sender.EnqueueResponse("to@example.org", SendSingleEmailResponse.Succeeded("initial"));
        sender.EnqueueResponse("to@example.org", next);
        sender.EnqueueResponse("cc@example.org", first);
        sender.EnqueueResponse("cc@example.org", SendSingleEmailResponse.Succeeded("later success"));
        sender.EnqueueResponse("bcc@example.org", second);
        var email = _Email("to@example.org") with
        {
            Destination = new EmailRequestDestination
            {
                ToAddresses = ["unscripted@example.org", "to@example.org"],
                CcAddresses = [new("to@example.org", "Same address"), "cc@example.org"],
                BccAddresses = ["bcc@example.org"],
            },
        };

        using var services = new ServiceCollection()
            .AddSingleton<IEmailSender>(sender)
            .AddSingleton<IBatchEmailSender>(sender)
            .BuildServiceProvider();
        var batch = await services
            .GetRequiredService<IBatchEmailSender>()
            .SendBatchAsync(new() { Emails = [email, email] }, AbortToken);

        batch.Results.Should().Equal(first, next);
        batch.SuccessCount.Should().Be(1);
        sender.Attempts.Select(a => a.Response).Should().Equal(first, next);
        sender.Accepted.Should().ContainSingle().Which.Response.Should().BeSameAs(next);
        (await services.GetRequiredService<IEmailSender>().SendAsync(_Email("bcc@example.org"), AbortToken))
            .Success.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_consume_separate_scripts_for_addresses_differing_only_by_case()
    {
        var sender = new RecordingEmailSender();
        var refusal = SendSingleEmailResponse.Failed("refused");
        sender.EnqueueResponse("a@example.org", SendSingleEmailResponse.Succeeded());
        sender.EnqueueResponse("A@example.org", refusal);
        var email = _Email("a@example.org") with
        {
            Destination = new() { ToAddresses = ["a@example.org", "A@example.org"] },
        };

        (await sender.SendAsync(email, AbortToken)).Should().BeSameAs(refusal);
        (await sender.SendAsync(_Email("A@example.org"), AbortToken)).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task should_reject_invalid_addresses_before_recording_any_email(string? address)
    {
        var sender = new RecordingEmailSender();
        var email = _Email("a@example.org");
        sender.EnqueueResponse("a@example.org", SendSingleEmailResponse.Failed("refused"));
        var send = async () => await sender.SendBatchAsync(new() { Emails = [email, _Email(address!)] }, AbortToken);

        await send.Should().ThrowAsync<ArgumentException>();
        sender.Attempts.Should().BeEmpty();
        (await sender.SendAsync(email, AbortToken)).Success.Should().BeFalse();
    }

    [Fact]
    public async Task should_snapshot_the_request_and_find_a_send_before_or_after_subscribing()
    {
        var sender = new RecordingEmailSender();
        var recipients = new List<EmailRequestAddress> { "a@example.org" };
        var cc = new List<EmailRequestAddress> { "cc@example.org" };
        var bcc = new List<EmailRequestAddress> { "bcc@example.org" };
        var replyTo = new List<EmailRequestAddress> { "reply@example.org" };
        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["campaign"] = "launch" };
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Test"] = "original" };
        byte[] bytes = [1, 2];
        var email = _Email("a@example.org") with
        {
            Destination = new()
            {
                ToAddresses = recipients,
                CcAddresses = cc,
                BccAddresses = bcc,
            },
            ReplyTo = replyTo,
            Tags = tags,
            Headers = headers,
            Attachments = [new() { Name = "example", File = bytes }],
        };
        var wait = sender.WaitForAttemptAsync(a => a.Request.Headers.ContainsKey("X-Test"), AbortToken);
        _ = await sender.SendAsync(_Email("other@example.org"), AbortToken);
        wait.IsCompleted.Should().BeFalse();
        _ = await sender.SendAsync(email, AbortToken);
        recipients.Clear();
        cc.Clear();
        bcc.Clear();
        replyTo.Clear();
        tags.Clear();
        headers.Clear();
        bytes[0] = 9;

        var match = await wait.Bounded();
        match.Request.Destination.ToAddresses.Should().ContainSingle().Which.EmailAddress.Should().Be("a@example.org");
        match.Request.Headers["X-Test"].Should().Be("original");
        match.Request.Destination.CcAddresses.Should().ContainSingle().Which.EmailAddress.Should().Be("cc@example.org");
        match
            .Request.Destination.BccAddresses.Should()
            .ContainSingle()
            .Which.EmailAddress.Should()
            .Be("bcc@example.org");
        match.Request.ReplyTo.Should().ContainSingle().Which.EmailAddress.Should().Be("reply@example.org");
        match.Request.Tags["campaign"].Should().Be("launch");
        match.Request.Attachments[0].File.ToArray().Should().Equal((byte)1, (byte)2);
        var existing = sender.WaitForAttemptAsync(a => a.Request.Attachments.Count > 0, AbortToken);
        existing.IsCompletedSuccessfully.Should().BeTrue();
        (await existing).Should().BeSameAs(match);
    }

    [Fact]
    public async Task should_leave_scripts_and_records_untouched_for_invalid_batches_and_cancelled_sends()
    {
        var sender = new RecordingEmailSender();
        var email = _Email("a@example.org");
        sender.EnqueueResponse("a@example.org", SendSingleEmailResponse.Failed("refused"));
        var invalid = async () =>
            await sender.SendBatchAsync(new() { Emails = [email, email with { MessageText = null }] }, AbortToken);
        await invalid.Should().ThrowAsync<InvalidOperationException>();
        var token = new CancellationToken(true);
        var single = sender.SendAsync(email, token).AsTask();
        var batch = sender.SendBatchAsync(new() { Emails = [email] }, token).AsTask();
        await single.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        await batch.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        single.IsCanceled.Should().BeTrue();
        batch.IsCanceled.Should().BeTrue();
        sender.Attempts.Should().BeEmpty();
        (await sender.SendAsync(email, AbortToken)).Success.Should().BeFalse();
        sender.Reset();
        sender.Attempts.Should().BeEmpty();
    }

    private static SendSingleEmailRequest _Email(string to) =>
        new()
        {
            From = "from@example.org",
            Destination = new() { ToAddresses = [to] },
            Subject = "Test",
            MessageText = "Hello",
        };
}
