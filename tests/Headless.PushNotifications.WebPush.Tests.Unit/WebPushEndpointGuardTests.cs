// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Headless.PushNotifications.WebPush.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class WebPushEndpointGuardTests : TestBase
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%1")]
    [InlineData("fc00::1")]
    [InlineData("fd00::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("2001::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:20::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("3fff::1")]
    [InlineData("5f00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::169.254.169.254")]
    [InlineData("64:ff9b:1::1")]
    public async Task should_reject_dns_resolved_non_public_ip_addresses_before_dialing(string ipText)
    {
        var resolved = IPAddress.Parse(ipText);
        var dialed = false;

        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("rebind.example.test", 443),
                (_, _) => ValueTask.FromResult<IPAddress[]>([resolved]),
                (_, _, _) =>
                {
                    dialed = true;

                    return ValueTask.FromResult<Stream>(Stream.Null);
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<WebPushEndpointBlockedException>();
        dialed.Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_mixed_dns_result_containing_any_non_public_ip_before_dialing()
    {
        var dialed = false;

        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("mixed.example.test", 443),
                (_, _) =>
                    ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")]),
                (_, _, _) =>
                {
                    dialed = true;

                    return ValueTask.FromResult<Stream>(Stream.Null);
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<WebPushEndpointBlockedException>();
        dialed.Should().BeFalse();
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost.")]
    [InlineData("sub.localhost")]
    [InlineData("sub.localhost.")]
    public async Task should_reject_localhost_hostnames_in_connect_callback_without_dns_lookup(string host)
    {
        var resolved = false;
        var dialed = false;

        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint(host, 443),
                (_, _) =>
                {
                    resolved = true;

                    return ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]);
                },
                (_, _, _) =>
                {
                    dialed = true;

                    return ValueTask.FromResult<Stream>(Stream.Null);
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<WebPushEndpointBlockedException>();
        resolved.Should().BeFalse();
        dialed.Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_name_resolution_error_when_dns_returns_no_addresses()
    {
        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("empty.example.test", 443),
                static (_, _) => ValueTask.FromResult<IPAddress[]>([]),
                static (_, _, _) => ValueTask.FromResult<Stream>(Stream.Null),
                AbortToken
            );

        var ex = await act.Should().ThrowExactlyAsync<HttpRequestException>();
        ex.Which.HttpRequestError.Should().Be(HttpRequestError.NameResolutionError);
    }

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("2606:4700::1")]
    [InlineData("::ffff:93.184.216.34")]
    [InlineData("64:ff9b::93.184.216.34")]
    public async Task should_dial_validated_public_ip_directly(string ipText)
    {
        var expected = IPAddress.Parse(ipText);
        IPAddress? dialedAddress = null;
        var dialedPort = 0;
        using var stream = new MemoryStream();

        var result = await WebPushEndpointGuard.ConnectAsync(
            new DnsEndPoint("push.example.test", 8443),
            (_, _) => ValueTask.FromResult<IPAddress[]>([expected]),
            (ip, port, _) =>
            {
                dialedAddress = ip;
                dialedPort = port;

                return ValueTask.FromResult<Stream>(stream);
            },
            AbortToken
        );

        result.Should().BeSameAs(stream);
        dialedAddress.Should().Be(expected);
        dialedPort.Should().Be(8443);
    }

    [Fact]
    public async Task should_fall_back_to_next_validated_public_ip_when_first_dial_fails()
    {
        var first = IPAddress.Parse("2606:4700::1");
        var second = IPAddress.Parse("93.184.216.34");
        List<IPAddress> attempted = [];
        using var stream = new MemoryStream();

        var result = await WebPushEndpointGuard.ConnectAsync(
            new DnsEndPoint("dualstack.example.test", 443),
            (_, _) => ValueTask.FromResult<IPAddress[]>([first, second]),
            (ip, _, _) =>
            {
                attempted.Add(ip);

                if (ip.Equals(first))
                {
                    return ValueTask.FromException<Stream>(new SocketException((int)SocketError.NetworkUnreachable));
                }

                return ValueTask.FromResult<Stream>(stream);
            },
            AbortToken
        );

        result.Should().BeSameAs(stream);
        attempted.Should().Equal(first, second);
    }

    [Fact]
    public async Task should_stop_dialing_immediately_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("cancel.example.test", 443),
                static (_, _) =>
                    ValueTask.FromResult<IPAddress[]>([
                        IPAddress.Parse("2606:4700::1"),
                        IPAddress.Parse("93.184.216.34"),
                    ]),
                (_, _, ct) =>
                {
                    attempts++;
                    cts.Cancel();

                    return ValueTask.FromException<Stream>(new OperationCanceledException(ct));
                },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_skip_dns_resolution_for_ip_literal_endpoints()
    {
        var resolved = false;
        IPAddress? dialedAddress = null;
        using var stream = new MemoryStream();

        var result = await WebPushEndpointGuard.ConnectAsync(
            new DnsEndPoint("93.184.216.34", 443),
            (_, _) =>
            {
                resolved = true;

                return ValueTask.FromResult<IPAddress[]>([]);
            },
            (ip, _, _) =>
            {
                dialedAddress = ip;

                return ValueTask.FromResult<Stream>(stream);
            },
            AbortToken
        );

        result.Should().BeSameAs(stream);
        resolved.Should().BeFalse();
        dialedAddress.Should().Be(IPAddress.Parse("93.184.216.34"));

        var blockedAct = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("127.0.0.1", 443),
                (_, _) =>
                {
                    resolved = true;

                    return ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]);
                },
                static (_, _, _) => ValueTask.FromResult<Stream>(Stream.Null),
                AbortToken
            );

        await blockedAct.Should().ThrowExactlyAsync<WebPushEndpointBlockedException>();
        resolved.Should().BeFalse();
    }

    [Fact]
    public async Task should_propagate_cancellation_during_dns_resolution_without_dialing()
    {
        using var cts = new CancellationTokenSource();
        var dialed = false;

        var act = async () =>
            await WebPushEndpointGuard.ConnectAsync(
                new DnsEndPoint("cancel-dns.example.test", 443),
                (_, ct) =>
                {
                    cts.Cancel();

                    return ValueTask.FromException<IPAddress[]>(new OperationCanceledException(ct));
                },
                (_, _, _) =>
                {
                    dialed = true;

                    return ValueTask.FromResult<Stream>(Stream.Null);
                },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        dialed.Should().BeFalse();
    }

    [Fact]
    public async Task should_fall_back_to_next_address_on_non_caller_cancellation_and_dispose_socket_on_cancelled_dial()
    {
        var first = IPAddress.Parse("2606:4700::1");
        var second = IPAddress.Parse("93.184.216.34");
        List<IPAddress> attempted = [];
        using var stream = new MemoryStream();

        var result = await WebPushEndpointGuard.ConnectAsync(
            new DnsEndPoint("timeout-fallback.example.test", 443),
            (_, _) => ValueTask.FromResult<IPAddress[]>([first, second]),
            (ip, _, _) =>
            {
                attempted.Add(ip);

                if (ip.Equals(first))
                {
                    // Simulate an internal per-attempt timeout rather than caller cancellation.
                    return ValueTask.FromException<Stream>(new OperationCanceledException());
                }

                return ValueTask.FromResult<Stream>(stream);
            },
            AbortToken
        );

        result.Should().BeSameAs(stream);
        attempted.Should().Equal(first, second);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var dialAct = async () => await WebPushEndpointGuard.DialAsync(IPAddress.Loopback, 1, cancelled.Token);
        await dialAct.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_fail_immediately_as_invalid_payload_without_retrying_when_dns_resolves_to_private_ip_in_pipeline()
    {
        using var subscription = WebPushTestRig.CreateSubscription(
            "https://rebind.example.test/sub/secret-cap-token-xyz"
        );
        var loggerProvider = new RecordingLoggerProvider();
        var keys = WebPushTestRig.CreateVapidKeyPair();
        var dnsCalls = 0;

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Warning);
            builder.AddProvider(loggerProvider);
        });

        SetupWebPushNotifications.AddWebPushCore(
            services,
            name: null,
            (s, n) =>
                s.Configure<WebPushOptions, WebPushOptionsValidator>(
                    o =>
                    {
                        o.Subject = "mailto:ops@example.com";
                        o.PublicKey = keys.PublicKey;
                        o.PrivateKey = keys.PrivateKey;
                    },
                    n
                ),
            configureClient: null,
            configureResilience: resilience =>
            {
                resilience.Retry.Delay = TimeSpan.Zero;
                resilience.Retry.UseJitter = false;
            },
            primaryHandlerFactory: sp =>
            {
                var handler = SetupWebPushNotifications.CreatePrimaryHandler(sp, name: null);
                handler.ConnectCallback = (context, ct) =>
                    WebPushEndpointGuard.ConnectAsync(
                        context.DnsEndPoint,
                        (_, _) =>
                        {
                            Interlocked.Increment(ref dnsCalls);

                            return ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("169.254.169.254")]);
                        },
                        static (_, _, _) => ValueTask.FromResult<Stream>(Stream.Null),
                        ct
                    );

                return handler;
            }
        );

        await using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsFailed().Should().BeTrue();
        response.FailureKind.Should().Be(PushFailureKind.InvalidPayload);
        response.FailureError.Should().NotContain("rebind.example.test").And.NotContain("169.254.169.254");
        dnsCalls.Should().Be(1, "blocked non-public destinations must never be retried");

        loggerProvider
            .Lines.Should()
            .ContainSingle(line => line.Contains("non-public endpoint", StringComparison.Ordinal));

        foreach (var line in loggerProvider.Lines)
        {
            line.Should()
                .NotContain("rebind.example.test")
                .And.NotContain("secret-cap-token-xyz")
                .And.NotContain("169.254.169.254");
        }
    }
}
