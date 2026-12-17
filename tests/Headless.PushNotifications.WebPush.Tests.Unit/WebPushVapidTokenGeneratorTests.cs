// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PushNotifications.WebPush;
using Headless.PushNotifications.WebPush.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class WebPushVapidTokenGeneratorTests : TestBase
{
    [Fact]
    public void should_generate_verifiable_es256_vapid_authorization_header()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var keyPair = WebPushTestRig.CreateVapidKeyPair();
        var options = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair.PublicKey,
            PrivateKey = keyPair.PrivateKey,
            TokenLifetime = TimeSpan.FromHours(6),
        };

        using var generator = new WebPushVapidTokenGenerator(clock);

        var header = generator.GetAuthorizationHeader("https://push.example.test:8443", options);

        WebPushTestRig.VerifyVapidAuthorization(
            header,
            keyPair,
            expectedAudience: "https://push.example.test:8443",
            expectedSubject: "mailto:ops@example.com",
            expectedNow: now,
            expectedLifetime: TimeSpan.FromHours(6)
        );
    }

    [Fact]
    public void should_cache_token_per_origin_and_refresh_before_expiry()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var keyPair = WebPushTestRig.CreateVapidKeyPair();
        var options = new WebPushOptions
        {
            Subject = "https://app.example.com",
            PublicKey = keyPair.PublicKey,
            PrivateKey = keyPair.PrivateKey,
            TokenLifetime = TimeSpan.FromHours(1),
        };

        using var generator = new WebPushVapidTokenGenerator(clock);

        var first = generator.GetAuthorizationHeader("https://fcm.googleapis.com", options);
        clock.Advance(TimeSpan.FromMinutes(30));
        var second = generator.GetAuthorizationHeader("https://fcm.googleapis.com", options);
        var otherOrigin = generator.GetAuthorizationHeader("https://updates.push.services.mozilla.com", options);

        second.Should().Be(first);
        otherOrigin.Should().NotBe(first);

        // Advance into the refresh lead window (last 5 minutes of the 1-hour lifetime).
        clock.Advance(TimeSpan.FromMinutes(26));
        var refreshed = generator.GetAuthorizationHeader("https://fcm.googleapis.com", options);

        refreshed.Should().NotBe(first);
        WebPushTestRig.VerifyVapidAuthorization(
            refreshed,
            keyPair,
            expectedAudience: "https://fcm.googleapis.com",
            expectedSubject: "https://app.example.com",
            expectedNow: clock.GetUtcNow(),
            expectedLifetime: TimeSpan.FromHours(1)
        );
    }

    [Fact]
    public void should_rotate_signer_when_options_keys_change_and_bound_origin_cache()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var keyPair1 = WebPushTestRig.CreateVapidKeyPair();
        var keyPair2 = WebPushTestRig.CreateVapidKeyPair();
        var options = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair1.PublicKey,
            PrivateKey = keyPair1.PrivateKey,
        };

        using var generator = new WebPushVapidTokenGenerator(clock);

        // Fill past the 128-origin cache limit to exercise bounded eviction.
        for (var i = 0; i < 140; i++)
        {
            var token = generator.GetAuthorizationHeader($"https://origin-{i}.example.test", options);
            token.Should().Contain(keyPair1.PublicKey);
        }

        // Rotate keys and verify the newly minted header signs with keyPair2.
        var rotated = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair2.PublicKey,
            PrivateKey = keyPair2.PrivateKey,
        };

        var rotatedHeader = generator.GetAuthorizationHeader("https://origin-0.example.test", rotated);
        WebPushTestRig.VerifyVapidAuthorization(
            rotatedHeader,
            keyPair2,
            expectedAudience: "https://origin-0.example.test",
            expectedSubject: "mailto:ops@example.com",
            expectedNow: clock.GetUtcNow(),
            expectedLifetime: rotated.TokenLifetime
        );
    }

    [Fact]
    public void should_throw_object_disposed_after_dispose()
    {
        var keyPair = WebPushTestRig.CreateVapidKeyPair();
        var options = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair.PublicKey,
            PrivateKey = keyPair.PrivateKey,
        };

        var generator = new WebPushVapidTokenGenerator(TimeProvider.System);
        generator.Dispose();
        generator.Dispose(); // idempotent

        var act = () => generator.GetAuthorizationHeader("https://push.example.test", options);
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_mint_new_token_immediately_when_token_lifetime_changes()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var keyPair = WebPushTestRig.CreateVapidKeyPair();

        var longLived = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair.PublicKey,
            PrivateKey = keyPair.PrivateKey,
            TokenLifetime = TimeSpan.FromHours(12),
        };
        var shortLived = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keyPair.PublicKey,
            PrivateKey = keyPair.PrivateKey,
            TokenLifetime = TimeSpan.FromMinutes(1),
        };

        using var generator = new WebPushVapidTokenGenerator(clock);

        var first = generator.GetAuthorizationHeader("https://push.example.test", longLived);
        var second = generator.GetAuthorizationHeader("https://push.example.test", shortLived);

        second.Should().NotBe(first);
        WebPushTestRig.VerifyVapidAuthorization(
            second,
            keyPair,
            expectedAudience: "https://push.example.test",
            expectedSubject: "mailto:ops@example.com",
            expectedNow: now,
            expectedLifetime: TimeSpan.FromMinutes(1)
        );
    }
}
