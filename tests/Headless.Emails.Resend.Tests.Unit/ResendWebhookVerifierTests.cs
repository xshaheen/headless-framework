// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails.Resend.Tracking;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ResendWebhookVerifierTests : TestBase
{
    private static readonly string _RawBase64Secret = Convert.ToBase64String(
        "0123456789abcdef0123456789abcdef"u8.ToArray()
    );

    private static readonly string _PrefixedSecret = "whsec_" + _RawBase64Secret;
    private static readonly DateTimeOffset _FixedNow = new(2026, 12, 21, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeProvider _FixedClock = new FixedTimeProvider(_FixedNow);

    [Fact]
    public void should_verify_valid_signature_with_and_without_whsec_prefix()
    {
        const string payload =
            """{"type":"email.delivered","created_at":"2026-12-21T16:00:00Z","data":{"email_id":"msg-1","from":"a@example.com","to":["b@example.com"],"subject":"Hi"}}""";
        const string svixId = "msg_01";
        var svixTimestamp = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = ResendWebhookVerifier.ComputeSignature(payload, svixId, svixTimestamp, _PrefixedSecret);

        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeTrue();

        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, signature, _RawBase64Secret, timeProvider: _FixedClock)
            .Should()
            .BeTrue();
    }

    [Fact]
    public void should_verify_when_signature_header_contains_multiple_rotated_signatures()
    {
        const string payload =
            """{"type":"email.sent","created_at":"2026-12-21T16:00:00Z","data":{"email_id":"msg-1","from":"a@example.com","to":["b@example.com"],"subject":"Hi"}}""";
        const string svixId = "msg_02";
        var svixTimestamp = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var validSig = ResendWebhookVerifier.ComputeSignature(payload, svixId, svixTimestamp, _PrefixedSecret);
        var rotatedHeader = $"v2,ignored v1,not-base64!!! v1,AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA= {validSig}";

        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, rotatedHeader, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeTrue();
    }

    [Fact]
    public void should_reject_tampered_payload_wrong_headers_or_wrong_secret()
    {
        const string payload = """{"type":"email.sent"}""";
        const string svixId = "msg_03";
        var svixTimestamp = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = ResendWebhookVerifier.ComputeSignature(payload, svixId, svixTimestamp, _PrefixedSecret);
        var otherSecret = "whsec_" + Convert.ToBase64String("fedcba9876543210fedcba9876543210"u8.ToArray());

        ResendWebhookVerifier
            .Verify(payload + " ", svixId, svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(payload, "msg_other", svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, signature, otherSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(null, svixId, svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(payload, "", svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(payload, svixId, "", signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, "", _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(-301, false)]
    [InlineData(-300, true)]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public void should_enforce_timestamp_replay_tolerance(long deltaSeconds, bool expectedValid)
    {
        const string payload = """{"type":"email.sent"}""";
        const string svixId = "msg_04";
        var svixTimestamp = (_FixedNow.ToUnixTimeSeconds() + deltaSeconds).ToString(CultureInfo.InvariantCulture);
        var signature = ResendWebhookVerifier.ComputeSignature(payload, svixId, svixTimestamp, _PrefixedSecret);

        ResendWebhookVerifier
            .Verify(payload, svixId, svixTimestamp, signature, _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .Be(expectedValid);
    }

    [Fact]
    public void should_verify_exact_second_match_with_zero_tolerance_when_clock_has_subsecond_ticks()
    {
        const string payload = """{"type":"email.sent"}""";
        const string svixId = "msg_zero_tol";
        var subSecondClock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 0, 0, 250, TimeSpan.Zero));
        var exactSecond = subSecondClock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = ResendWebhookVerifier.ComputeSignature(payload, svixId, exactSecond, _PrefixedSecret);

        ResendWebhookVerifier
            .Verify(
                payload,
                svixId,
                exactSecond,
                signature,
                _PrefixedSecret,
                tolerance: TimeSpan.Zero,
                timeProvider: subSecondClock
            )
            .Should()
            .BeTrue();

        var oneSecondOff = (subSecondClock.GetUtcNow().ToUnixTimeSeconds() - 1).ToString(CultureInfo.InvariantCulture);
        var offSignature = ResendWebhookVerifier.ComputeSignature(payload, svixId, oneSecondOff, _PrefixedSecret);

        ResendWebhookVerifier
            .Verify(
                payload,
                svixId,
                oneSecondOff,
                offSignature,
                _PrefixedSecret,
                tolerance: TimeSpan.Zero,
                timeProvider: subSecondClock
            )
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(
        """{"type":"email.sent","created_at":"2026-12-21T16:00:00Z","data":{"created_at":"2026-12-21T16:00:00Z","email_id":"e-1","from":"a@example.com","subject":"Hi"}}"""
    )]
    [InlineData(
        """{"type":"email.sent","created_at":"2026-12-21T16:00:00Z","data":{"created_at":"2026-12-21T16:00:00Z","email_id":"e-1","from":"a@example.com","to":null,"subject":"Hi"}}"""
    )]
    public void should_yield_empty_to_list_when_to_is_omitted_or_null(string payload)
    {
        var ts = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = ResendWebhookVerifier.ComputeSignature(payload, "msg_no_to", ts, _PrefixedSecret);

        var ok = ResendWebhookVerifier.TryVerifyAndDeserialize(
            payload,
            "msg_no_to",
            ts,
            sig,
            _PrefixedSecret,
            out var evt,
            timeProvider: _FixedClock
        );

        ok.Should().BeTrue();
        evt.Should().NotBeNull();
        evt!.Data.To.Should().NotBeNull().And.BeEmpty();
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("999999999999999999")]
    public void should_return_false_for_invalid_or_out_of_range_timestamp(string badTimestamp)
    {
        ResendWebhookVerifier
            .Verify("{}", "msg_05", badTimestamp, "v1,abc", _PrefixedSecret, timeProvider: _FixedClock)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("whsec_")]
    [InlineData("whsec_not-valid-base64!!!")]
    public void should_throw_for_invalid_signing_secret(string badSecret)
    {
        var act = () =>
            ResendWebhookVerifier.Verify("{}", "msg", "100", "v1,abc", badSecret, timeProvider: _FixedClock);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_throw_for_negative_tolerance()
    {
        var act = () =>
            ResendWebhookVerifier.Verify(
                "{}",
                "msg",
                "100",
                "v1,abc",
                _PrefixedSecret,
                tolerance: TimeSpan.FromSeconds(-1),
                timeProvider: _FixedClock
            );

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_verify_and_deserialize_bounce_event_preserving_tags_headers_and_extension_data()
    {
        const string payload = """
            {
              "type": "email.bounced",
              "created_at": "2026-12-21T16:00:00Z",
              "extra_envelope": "kept",
              "data": {
                "created_at": "2026-12-21T15:59:50Z",
                "email_id": "4ef9a417-02e9-4d39-ad75-9611e0fcc33c",
                "message_id": "<abc@resend.dev>",
                "from": "Acme <from@example.com>",
                "to": ["bounced@example.com"],
                "subject": "Welcome",
                "headers": [{"name": "X-Ref", "value": "order-1"}],
                "tags": {"category": "onboarding"},
                "bounce": {
                  "message": "Mailbox does not exist",
                  "type": "Permanent",
                  "subType": "NoEmail",
                  "diagnosticCode": ["smtp; 550 5.1.1 user unknown"]
                },
                "future_field": 42
              }
            }
            """;

        var ts = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = ResendWebhookVerifier.ComputeSignature(payload, "msg_bounce", ts, _PrefixedSecret);

        var ok = ResendWebhookVerifier.TryVerifyAndDeserialize(
            payload,
            "msg_bounce",
            ts,
            sig,
            _PrefixedSecret,
            out var evt,
            timeProvider: _FixedClock
        );

        ok.Should().BeTrue();
        evt.Should().NotBeNull();
        evt!.EventType.Should().Be(ResendWebhookEventTypes.EmailBounced);
        evt.ExtensionData.Should().ContainKey("extra_envelope");
        evt.Data.EmailId.Should().Be("4ef9a417-02e9-4d39-ad75-9611e0fcc33c");
        evt.Data.MessageId.Should().Be("<abc@resend.dev>");
        evt.Data.From.Should().Be("Acme <from@example.com>");
        evt.Data.To.Should().Equal("bounced@example.com");
        evt.Data.Headers.Should().ContainSingle(static h => h.Name == "X-Ref" && h.Value == "order-1");
        evt.Data.Tags.Should().Contain(new KeyValuePair<string, string>("category", "onboarding"));
        evt.Data.Bounce.Should().NotBeNull();
        evt.Data.Bounce!.Type.Should().Be("Permanent");
        evt.Data.Bounce.SubType.Should().Be("NoEmail");
        evt.Data.Bounce.Message.Should().Be("Mailbox does not exist");
        evt.Data.Bounce.DiagnosticCode.Should().ContainSingle(static c => c.Contains("550"));
        evt.Data.ExtensionData.Should().ContainKey("future_field");
    }

    [Fact]
    public void should_deserialize_click_open_failed_suppressed_and_received_events()
    {
        const string payload = """
            {
              "type": "email.clicked",
              "created_at": "2026-12-21T16:00:00Z",
              "data": {
                "created_at": "2026-12-21T15:59:00Z",
                "email_id": "email-click-1",
                "from": "from@example.com",
                "to": ["to@example.com"],
                "cc": ["cc@example.com"],
                "bcc": ["bcc@example.com"],
                "reply_to": ["reply@example.com"],
                "received_for": ["inbox@example.com"],
                "subject": "Promo",
                "broadcast_id": "bc-1",
                "template_id": "tpl-1",
                "attachments": [{"id":"att-1","content_type":"image/png","filename":"logo.png","content_disposition":"inline","content_id":"logo"}],
                "click": {"ipAddress":"203.0.113.1","link":"https://example.com/go","timestamp":"2026-12-21T16:00:00Z","userAgent":"Mozilla/5.0"},
                "open": {"ipAddress":"203.0.113.1","timestamp":"2026-12-21T15:59:30Z","userAgent":"Mozilla/5.0"},
                "failed": {"reason":"Daily quota exceeded"},
                "suppressed": {"message":"Suppressed","type":"Suppressed","reason":"previous_bounce","diagnosticCode":["550"]}
              }
            }
            """;

        var ts = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = ResendWebhookVerifier.ComputeSignature(payload, "msg_click", ts, _PrefixedSecret);

        var ok = ResendWebhookVerifier.TryVerifyAndDeserialize(
            payload,
            "msg_click",
            ts,
            sig,
            _PrefixedSecret,
            out var evt,
            timeProvider: _FixedClock
        );

        ok.Should().BeTrue();
        evt!.Data.Click!.Link.Should().Be("https://example.com/go");
        evt.Data.Click.ClickedAt.Should().Be(_FixedNow);
        evt.Data.Open!.OpenedAt.Should().Be(_FixedNow.AddSeconds(-30));
        evt.Data.Failed!.Reason.Should().Be("Daily quota exceeded");
        evt.Data.Suppressed!.Reason.Should().Be("previous_bounce");
        evt.Data.Attachments.Should().ContainSingle(static a => a.ContentId == "logo");
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"type":"","data":{}}""")]
    [InlineData("""{"type":"email.sent"}""")]
    public void should_return_false_when_verified_payload_is_malformed_or_incomplete(string payload)
    {
        var ts = _FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sig = ResendWebhookVerifier.ComputeSignature(payload, "msg_bad", ts, _PrefixedSecret);

        ResendWebhookVerifier
            .TryVerifyAndDeserialize(
                payload,
                "msg_bad",
                ts,
                sig,
                _PrefixedSecret,
                out var evt,
                timeProvider: _FixedClock
            )
            .Should()
            .BeFalse();
        evt.Should().BeNull();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
