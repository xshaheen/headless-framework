// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Emails.Aws.Tracking;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class SesWebhookVerifierTests : TestBase
{
    private const string _BounceEvent = """
        {
          "eventType": "Bounce",
          "mail": { "messageId": "ses-1", "source": "sender@example.com" },
          "bounce": { "bounceType": "Permanent", "bouncedRecipients": [{ "emailAddress": "gone@example.com" }] }
        }
        """;

    private static readonly DateTimeOffset _Now = new(2026, 1, 2, 3, 5, 0, TimeSpan.Zero);

    private readonly SnsMessageBuilder _sns = new();
    private readonly FakeTimeProvider _clock = new(_Now);
    private readonly RecordingLoggerProvider _logs = new();
    private readonly StubHttpMessageHandler _http;
    private Func<HttpRequestMessage, HttpResponseMessage> _respond;

    public SesWebhookVerifierTests()
    {
        var pem = _sns.CreateCertificatePem(_Now.AddDays(-1), _Now.AddDays(30));
        _respond = request =>
            string.Equals(request.RequestUri!.AbsoluteUri, SnsMessageBuilder.CertificateUrl, StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = new StringContent(pem) }
                : new(HttpStatusCode.OK);
        _http = new StubHttpMessageHandler(request => _respond(request));
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _sns.Dispose();
        _http.Dispose();
        _logs.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("Amazon SES Email Event Notification")]
    [InlineData(null)]
    public async Task should_yield_the_event_when_a_configured_topic_signed_it(string? subject)
    {
        await using var provider = _BuildProvider();

        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(_BounceEvent, subject)));

        result.IsVerified.Should().BeTrue();
        result.Status.Should().Be(SesWebhookStatus.Verified);
        result.RefusalReason.Should().BeNull();
        result.Message!.Type.Should().Be(SesWebhookMessageType.Notification);
        result.Message.MessageId.Should().Be("message-1");
        result.Message.TopicArn.Should().Be(SnsMessageBuilder.TopicArn);
        result.Message.PublishedAt.Should().Be(new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero));
        result.Message.Body.Should().Be(_BounceEvent);
        result.Message.Notification!.EventType.Should().Be(EmailEventTypes.Bounce);
        result.Message.Notification.Mail.MessageId.Should().Be("ses-1");
        result.Message.Notification.Bounce!.BounceType.Should().Be("Permanent");
    }

    [Theory]
    [InlineData("Message", "{}")]
    [InlineData("Subject", "another subject")]
    [InlineData("MessageId", "message-9")]
    [InlineData("Timestamp", "2026-01-02T03:04:06.678Z")]
    [InlineData("Signature", "AAAA")]
    public async Task should_refuse_a_message_changed_after_signing(string field, string value)
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        _sns.Sign(fields);
        fields[field] = value;

        var result = await _VerifyAsync(provider, JsonSerializer.Serialize(fields));

        _AssertRefused(result, SesWebhookRefusalReason.InvalidSignature);
    }

    [Fact]
    public async Task should_refuse_a_message_whose_type_was_changed_after_signing()
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Confirmation("UnsubscribeConfirmation");
        _sns.Sign(fields);
        fields["Type"] = "SubscriptionConfirmation";

        var result = await _VerifyAsync(provider, JsonSerializer.Serialize(fields));

        _AssertRefused(result, SesWebhookRefusalReason.InvalidSignature);
    }

    [Fact]
    public async Task should_refuse_a_valid_message_of_another_topic_without_a_request()
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        fields["TopicArn"] = "arn:aws:sns:us-east-1:999999999999:ses-events";

        var result = await _VerifyAsync(provider, _sns.Sign(fields));

        _AssertRefused(result, SesWebhookRefusalReason.UnknownTopic);
        _http.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_a_message_relabelled_with_a_configured_topic()
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        fields["TopicArn"] = "arn:aws:sns:us-east-1:999999999999:ses-events";
        _sns.Sign(fields);
        fields["TopicArn"] = SnsMessageBuilder.TopicArn;

        var result = await _VerifyAsync(provider, JsonSerializer.Serialize(fields));

        _AssertRefused(result, SesWebhookRefusalReason.InvalidSignature);
    }

    [Theory]
    [InlineData("1", false, false)]
    [InlineData("1", true, true)]
    [InlineData("2", true, true)]
    [InlineData("3", true, false)]
    [InlineData(null, true, false)]
    public async Task should_accept_version_1_only_when_opted_in(string? version, bool allowVersion1, bool accepted)
    {
        await using var provider = _BuildProvider(options => options.AllowSignatureVersion1 = allowVersion1);
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        fields["SignatureVersion"] = version;

        var result = await _VerifyAsync(provider, _sns.Sign(fields));

        if (accepted)
        {
            result.IsVerified.Should().BeTrue();
        }
        else
        {
            _AssertRefused(result, SesWebhookRefusalReason.UnsupportedSignatureVersion);
            _http.CallCount.Should().Be(0);
        }
    }

    [Theory]
    [InlineData("https://sns.us-east-1.amazonaws.com.attacker.example/cert.pem")]
    [InlineData("https://attacker.example/cert.pem")]
    [InlineData("https://sns.eu-west-1.amazonaws.com/cert.pem")]
    [InlineData("http://sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com:8443/cert.pem")]
    [InlineData("https://user@sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.pem?Action=Publish")]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.pem#fragment")]
    [InlineData("https://sns.us-east-1.amazonaws.com/?Action=GetTopicAttributes&x=.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com/folder/cert.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.txt")]
    [InlineData("/cert.pem")]
    [InlineData("")]
    [InlineData(null)]
    public async Task should_refuse_a_certificate_url_outside_the_topic_region_host(string? url)
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        fields["SigningCertURL"] = url;

        var result = await _VerifyAsync(provider, _sns.Sign(fields));

        _AssertRefused(result, SesWebhookRefusalReason.UntrustedCertificateUrl);
        _http.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_expect_the_china_host_for_a_china_topic()
    {
        const string topicArn = "arn:aws-cn:sns:cn-north-1:123456789012:ses-events";
        const string certificateUrl = "https://sns.cn-north-1.amazonaws.com.cn/SimpleNotificationService-1.pem";
        var pem = _sns.CreateCertificatePem(_Now.AddDays(-1), _Now.AddDays(1));
        _respond = _ => new(HttpStatusCode.OK) { Content = new StringContent(pem) };
        await using var provider = _BuildProvider(options => options.TopicArns = [topicArn]);
        var fields = SnsMessageBuilder.Notification(_BounceEvent);
        fields["TopicArn"] = topicArn;

        fields["SigningCertURL"] = "https://sns.cn-north-1.amazonaws.com/SimpleNotificationService-1.pem";
        var wrongPartition = await _VerifyAsync(provider, _sns.Sign(fields));
        fields["SigningCertURL"] = certificateUrl;
        var rightPartition = await _VerifyAsync(provider, _sns.Sign(fields));

        _AssertRefused(wrongPartition, SesWebhookRefusalReason.UntrustedCertificateUrl);
        rightPartition.IsVerified.Should().BeTrue();
    }

    public static TheoryData<string> CertificateFailures =>
        ["500", "302", "network", "timeout", "text", "ec-key", "oversized"];

    [Theory]
    [MemberData(nameof(CertificateFailures))]
    public async Task should_report_an_unreadable_certificate_apart_from_a_refusal_and_recover(string failure)
    {
        await using var provider = _BuildProvider();
        var body = _sns.Sign(SnsMessageBuilder.Notification(_BounceEvent));
        var healthy = _respond;
        _respond = _ => _Fail(failure);

        var failed = await _VerifyAsync(provider, body);
        _respond = healthy;
        var recovered = await _VerifyAsync(provider, body);

        failed.Status.Should().Be(SesWebhookStatus.CertificateUnavailable);
        failed.IsVerified.Should().BeFalse();
        failed.Message.Should().BeNull();
        failed.RefusalReason.Should().BeNull();
        recovered.IsVerified.Should().BeTrue();
    }

    [Fact]
    public async Task should_propagate_the_callers_cancellation()
    {
        await using var provider = _BuildProvider();
        using var cancellation = new CancellationTokenSource();
        _respond = _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        var verifier = provider.GetRequiredService<SesWebhookVerifier>();

        var act = async () =>
            await verifier.VerifyAsync(_sns.Sign(SnsMessageBuilder.Notification(_BounceEvent)), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_propagate_the_callers_cancellation_of_a_confirmation()
    {
        await using var provider = _BuildProvider();
        using var cancellation = new CancellationTokenSource();
        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Confirmation()));
        _respond = _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        var verifier = provider.GetRequiredService<SesWebhookVerifier>();

        var act = async () => await verifier.ConfirmSubscriptionAsync(result.Message!, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_read_a_certificate_once_and_again_after_it_expires()
    {
        await using var provider = _BuildProvider();
        var body = _sns.Sign(SnsMessageBuilder.Notification(_BounceEvent));

        await _VerifyAsync(provider, body);
        await _VerifyAsync(provider, body);
        _http.CallCount.Should().Be(1);

        _clock.Advance(TimeSpan.FromDays(31));
        var expired = await _VerifyAsync(provider, body);

        expired.Status.Should().Be(SesWebhookStatus.CertificateUnavailable);
        _http.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task should_confirm_a_verified_subscription_once()
    {
        await using var provider = _BuildProvider();
        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Confirmation()));
        _http.Clear();

        result.Message!.Type.Should().Be(SesWebhookMessageType.SubscriptionConfirmation);
        result.Message.Notification.Should().BeNull();
        result.Message.Body.Should().BeNull();
        var confirmed = await _ConfirmAsync(provider, result.Message);

        confirmed.Should().BeTrue();
        _http.Requests.Should().ContainSingle().Which.RequestUri.Should().Be(new Uri(SnsMessageBuilder.SubscribeUrl));
    }

    [Theory]
    [InlineData("https://attacker.example/?Action=ConfirmSubscription")]
    [InlineData("https://sns.eu-west-1.amazonaws.com/?Action=ConfirmSubscription")]
    [InlineData("http://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription")]
    [InlineData(null)]
    public async Task should_never_request_a_subscribe_url_on_another_host(string? url)
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Confirmation();
        fields["SubscribeURL"] = url;

        var result = await _VerifyAsync(provider, _sns.Sign(fields));

        _AssertRefused(result, SesWebhookRefusalReason.UntrustedSubscribeUrl);
        _http.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("500")]
    [InlineData("302")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task should_report_a_failed_confirmation_as_false(string failure)
    {
        await using var provider = _BuildProvider();
        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Confirmation()));
        _respond = _ => _Fail(failure);

        var confirmed = await _ConfirmAsync(provider, result.Message!);

        confirmed.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_to_confirm_a_message_of_another_type()
    {
        await using var provider = _BuildProvider();
        var notification = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(_BounceEvent)));
        var unsubscribe = await _VerifyAsync(
            provider,
            _sns.Sign(SnsMessageBuilder.Confirmation("UnsubscribeConfirmation"))
        );
        _http.Clear();

        unsubscribe.Message!.Type.Should().Be(SesWebhookMessageType.UnsubscribeConfirmation);

        foreach (var message in (SesWebhookMessage[])[notification.Message!, unsubscribe.Message])
        {
            var act = async () => await _ConfirmAsync(provider, message);
            await act.Should().ThrowAsync<ArgumentException>().WithParameterName("message");
        }

        _http.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("Successfully validated SNS topic for Amazon SES event publishing.")]
    [InlineData("""{ "notificationType": "Bounce", "mail": { "messageId": "ses-1" } }""")]
    [InlineData("""{ "eventType": "Bounce" }""")]
    [InlineData("""{ "eventType": "Bounce", "mail": "not an object" }""")]
    [InlineData("null")]
    public async Task should_verify_a_notification_without_an_event_record_and_keep_its_text(string text)
    {
        await using var provider = _BuildProvider();

        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(text)));

        result.IsVerified.Should().BeTrue();
        result.Message!.Notification.Should().BeNull();
        result.Message.Body.Should().Be(text);
        _logs.Entries.Should().ContainSingle(entry => entry.EventId.Name == "SesWebhookNotificationWithoutEvent");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{ "Type": 1 }""")]
    [InlineData("""{ "Message": "\ud800" }""")]
    public async Task should_refuse_a_body_that_is_not_an_sns_message(string? body)
    {
        await using var provider = _BuildProvider();

        var result = await _VerifyAsync(provider, body);

        _AssertRefused(result, SesWebhookRefusalReason.MalformedMessage);
    }

    [Fact]
    public async Task should_refuse_a_body_with_an_unpaired_surrogate()
    {
        await using var provider = _BuildProvider();
        // Built at run time, because an attribute argument cannot carry an unpaired surrogate.
        var body = new string(['"', (char)0xD800, '"']);

        var result = await _VerifyAsync(provider, body);

        _AssertRefused(result, SesWebhookRefusalReason.MalformedMessage);
    }

    [Fact]
    public async Task should_refuse_a_captured_message_whose_subject_was_moved_into_its_id()
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Notification(_BounceEvent, "a subject");
        _sns.Sign(fields);
        // The signed text is unchanged, so only the line break gives the forgery away.
        fields["MessageId"] += "\nSubject\na subject";
        fields.Remove("Subject");

        var result = await _VerifyAsync(provider, JsonSerializer.Serialize(fields));

        _AssertRefused(result, SesWebhookRefusalReason.MalformedMessage);
    }

    [Fact]
    public async Task should_verify_non_ascii_text_with_line_breaks()
    {
        await using var provider = _BuildProvider();
        const string text = "تم التسليم\nالسطر الثاني 📬";

        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(text, "إشعار")));

        result.IsVerified.Should().BeTrue();
        result.Message!.Body.Should().Be(text);
    }

    [Theory]
    [InlineData("bounce")]
    [InlineData("complaint")]
    [InlineData("delivery")]
    [InlineData("deliveryDelay")]
    public async Task should_yield_empty_arrays_when_the_event_omits_them(string property)
    {
        await using var provider = _BuildProvider();
        var text = $$"""{ "eventType": "Any", "mail": { "messageId": "ses-1" }, "{{property}}": {} }""";

        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(text)));

        var notification = result.Message!.Notification!;
        notification.Mail.Destination.Should().BeEmpty();
        Array? recipients = property switch
        {
            "bounce" => notification.Bounce!.BouncedRecipients,
            "complaint" => notification.Complaint!.ComplainedRecipients,
            "delivery" => notification.Delivery!.Recipients,
            _ => notification.DeliveryDelay!.DelayedRecipients,
        };
        recipients.Should().NotBeNull();
        recipients!.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_declare_delayed_recipient_status_and_diagnostic_code_nullable_and_deserialize_when_omitted()
    {
        var nullability = new System.Reflection.NullabilityInfoContext();
        nullability
            .Create(typeof(DelayedRecipient).GetProperty(nameof(DelayedRecipient.Status))!)
            .ReadState.Should()
            .Be(System.Reflection.NullabilityState.Nullable);
        nullability
            .Create(typeof(DelayedRecipient).GetProperty(nameof(DelayedRecipient.DiagnosticCode))!)
            .ReadState.Should()
            .Be(System.Reflection.NullabilityState.Nullable);

        await using var provider = _BuildProvider();
        const string text = """
            {
                "eventType": "DeliveryDelay",
                "mail": { "messageId": "ses-delay-1" },
                "deliveryDelay": {
                    "delayType": "InternalFailure",
                    "delayedRecipients": [
                        { "emailAddress": "delayed@example.com" }
                    ]
                }
            }
            """;

        var result = await _VerifyAsync(provider, _sns.Sign(SnsMessageBuilder.Notification(text)));

        result.IsVerified.Should().BeTrue();
        var recipient = result.Message!.Notification!.DeliveryDelay!.DelayedRecipients.Should().ContainSingle().Subject;
        recipient.EmailAddress.Should().Be("delayed@example.com");
        recipient.Status.Should().BeNull();
        recipient.DiagnosticCode.Should().BeNull();
    }

    [Theory]
    [InlineData("Type", null)]
    [InlineData("Type", "Other")]
    [InlineData("MessageId", null)]
    [InlineData("TopicArn", null)]
    [InlineData("Message", null)]
    [InlineData("Timestamp", null)]
    [InlineData("Timestamp", "yesterday")]
    [InlineData("Token", null)]
    [InlineData("Signature", null)]
    [InlineData("Signature", "not base64!")]
    public async Task should_refuse_an_incomplete_message(string field, string? value)
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Confirmation();
        _sns.Sign(fields);
        fields[field] = value;

        var result = await _VerifyAsync(provider, JsonSerializer.Serialize(fields));

        _AssertRefused(result, SesWebhookRefusalReason.MalformedMessage);
        _http.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_never_log_the_token_or_the_subscribe_url()
    {
        await using var provider = _BuildProvider();
        var fields = SnsMessageBuilder.Confirmation();
        var body = _sns.Sign(fields);
        fields["MessageId"] = "changed";
        await _VerifyAsync(provider, JsonSerializer.Serialize(fields));
        var result = await _VerifyAsync(provider, body);
        await _ConfirmAsync(provider, result.Message!);
        _respond = request => throw new HttpRequestException($"Failed to reach {request.RequestUri}");
        await _ConfirmAsync(provider, result.Message!);
        _respond = _ => new(HttpStatusCode.Forbidden);
        await _ConfirmAsync(provider, result.Message!);

        var rendered = _logs.Entries.Select(entry => entry.Rendered).ToList();

        rendered.Should().HaveCountGreaterThanOrEqualTo(3);
        rendered.Should().NotContain(text => text.Contains(SnsMessageBuilder.Token));
        rendered.Should().NotContain(text => text.Contains("ConfirmSubscription"));
    }

    private HttpResponseMessage _Fail(string failure)
    {
        return failure switch
        {
            "500" => new(HttpStatusCode.InternalServerError),
            "302" => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://attacker.example/c.pem") } },
            "network" => throw new HttpRequestException("connection refused"),
            "timeout" => throw new TaskCanceledException("timed out", new TimeoutException()),
            "text" => new(HttpStatusCode.OK) { Content = new StringContent("<html></html>") },
            // A valid certificate, so only the size limit can refuse it.
            "oversized" => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    _sns.CreateCertificatePem(_Now.AddDays(-1), _Now.AddDays(30)) + new string('\n', 64 * 1024)
                ),
            },
            "ec-key" => new(HttpStatusCode.OK) { Content = new StringContent(_CreateEcCertificatePem()) },
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, message: null),
        };
    }

    private static string _CreateEcCertificatePem()
    {
        using var key = System.Security.Cryptography.ECDsa.Create();
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=test",
            key,
            System.Security.Cryptography.HashAlgorithmName.SHA256
        );
        using var certificate = request.CreateSelfSigned(_Now.AddDays(-1), _Now.AddDays(1));

        return certificate.ExportCertificatePem();
    }

    private ServiceProvider _BuildProvider(Action<SesWebhookOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddHeadlessSesWebhooks(options =>
        {
            options.TopicArns.Add(SnsMessageBuilder.TopicArn);
            configure?.Invoke(options);
        });
        services.AddHttpClient(SesWebhookVerifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _http);

        return services.BuildServiceProvider();
    }

    private static async Task<SesWebhookVerificationResult> _VerifyAsync(ServiceProvider provider, string? body)
    {
        return await provider.GetRequiredService<SesWebhookVerifier>().VerifyAsync(body, AbortToken);
    }

    private static async Task<bool> _ConfirmAsync(ServiceProvider provider, SesWebhookMessage message)
    {
        return await provider.GetRequiredService<SesWebhookVerifier>().ConfirmSubscriptionAsync(message, AbortToken);
    }

    private static void _AssertRefused(SesWebhookVerificationResult result, SesWebhookRefusalReason reason)
    {
        result.Status.Should().Be(SesWebhookStatus.Refused);
        result.RefusalReason.Should().Be(reason);
        result.IsVerified.Should().BeFalse();
        result.Message.Should().BeNull();
    }
}
