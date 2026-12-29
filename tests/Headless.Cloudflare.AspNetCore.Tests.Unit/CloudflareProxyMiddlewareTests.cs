// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Headless.Api;
using Headless.Cloudflare;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Tests.CloudflareProxyTestHost;

namespace Tests;

public sealed class CloudflareProxyMiddlewareTests : TestBase
{
    private const string _SecretHeader = "X-Origin-Secret";

    // Fake 32-byte secrets: the middleware only compares them with the header value.
    private static readonly string _Secret = new('a', 32);
    private static readonly string _NextSecret = new('b', 32);

    [Fact]
    public async Task should_take_the_visitor_address_scheme_ray_and_location_from_a_cloudflare_edge()
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(
            EdgeIpv4,
            request =>
            {
                request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.7";
                request.Headers[CloudflareHeaders.Visitor] = """{"scheme":"https"}""";
                request.Headers[CloudflareHeaders.Ray] = "8f1a2b3c4d5e6f70-CDG";
                request.Headers[CloudflareHeaders.IpCountry] = "FR";
                request.Headers[CloudflareHeaders.IpCity] = "Paris";
                request.Headers[CloudflareHeaders.Region] = "Ile-de-France";
                request.Headers[CloudflareHeaders.RegionCode] = "IDF";
                request.Headers[CloudflareHeaders.PostalCode] = "75001";
                request.Headers[CloudflareHeaders.IpLatitude] = "48.85660";
                request.Headers[CloudflareHeaders.IpLongitude] = "2.35220";
                request.Headers[CloudflareHeaders.Timezone] = "Europe/Paris";
            },
            cancellationToken: AbortToken
        );

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.7"));
        context.Request.Scheme.Should().Be("https");
        var cloudflare = context.GetCloudflareRequest();
        cloudflare.Should().NotBeNull();
        cloudflare!.IsFromCloudflare.Should().BeTrue();
        cloudflare.RayId.Should().Be("8f1a2b3c4d5e6f70");
        cloudflare.Colo.Should().Be("CDG");
        cloudflare.Country.Should().Be("FR");
        cloudflare.City.Should().Be("Paris");
        cloudflare.Region.Should().Be("Ile-de-France");
        cloudflare.RegionCode.Should().Be("IDF");
        cloudflare.PostalCode.Should().Be("75001");
        cloudflare.Latitude.Should().Be(48.8566);
        cloudflare.Longitude.Should().Be(2.3522);
        cloudflare.Timezone.Should().Be("Europe/Paris");
        cloudflare.IsTorExitNode.Should().BeFalse();
    }

    [Theory]
    [InlineData(EdgeIpv6)]
    [InlineData("::ffff:" + EdgeIpv4)]
    public async Task should_verify_an_ipv6_edge_and_an_ipv4_edge_seen_as_an_ipv4_mapped_address(string peer)
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(
            peer,
            request => request.Headers[CloudflareHeaders.ConnectingIp] = "::ffff:203.0.113.7",
            cancellationToken: AbortToken
        );

        context.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
        // A mapped client address is stored in its IPv4 form, as every IP check downstream compares it.
        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.7"));
    }

    [Fact]
    public async Task should_trust_no_cloudflare_header_from_a_peer_outside_cloudflare()
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(
            Stranger,
            request =>
            {
                request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.7";
                request.Headers[CloudflareHeaders.Visitor] = """{"scheme":"https"}""";
                request.Headers[CloudflareHeaders.Ray] = "8f1a2b3c4d5e6f70-CDG";
                request.Headers[CloudflareHeaders.IpCountry] = "FR";
            },
            cancellationToken: AbortToken
        );

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Stranger));
        context.Request.Scheme.Should().Be("http");
        var cloudflare = context.GetCloudflareRequest()!;
        cloudflare.IsFromCloudflare.Should().BeFalse();
        cloudflare.RayId.Should().BeNull();
        cloudflare.Country.Should().BeNull();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task should_treat_a_request_with_no_peer_address_as_unverified()
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(peer: null, cancellationToken: AbortToken);

        context.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
    }

    [Fact]
    public async Task should_trust_an_additional_proxy_network_and_loopback_only_when_configured()
    {
        await using var strict = await StartAsync(cancellationToken: AbortToken);
        await using var relaxed = await StartAsync(
            options =>
            {
                options.AdditionalTrustedProxies = ["10.0.0.0/8"];
                options.TrustLoopbackProxy = true;
            },
            cancellationToken: AbortToken
        );

        (await strict.SendAsync("10.1.2.3", cancellationToken: AbortToken))
            .GetCloudflareRequest()!
            .IsFromCloudflare.Should()
            .BeFalse();
        (await strict.SendAsync("127.0.0.1", cancellationToken: AbortToken))
            .GetCloudflareRequest()!
            .IsFromCloudflare.Should()
            .BeFalse();
        (await relaxed.SendAsync("10.1.2.3", cancellationToken: AbortToken))
            .GetCloudflareRequest()!
            .IsFromCloudflare.Should()
            .BeTrue();
        (await relaxed.SendAsync("::1", cancellationToken: AbortToken))
            .GetCloudflareRequest()!
            .IsFromCloudflare.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_ignore_true_client_ip_unless_opted_in_and_cf_connecting_ip_is_absent()
    {
        await using var strict = await StartAsync(cancellationToken: AbortToken);
        await using var optedIn = await StartAsync(
            options => options.TrustTrueClientIpHeader = true,
            cancellationToken: AbortToken
        );

        static void TrueClientOnly(HttpRequest request) =>
            request.Headers[CloudflareHeaders.TrueClientIp] = "203.0.113.50";

        static void Both(HttpRequest request)
        {
            request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.7";
            request.Headers[CloudflareHeaders.TrueClientIp] = "203.0.113.50";
        }

        static void InvalidConnectingIp(HttpRequest request)
        {
            request.Headers[CloudflareHeaders.ConnectingIp] = "not-an-address";
            request.Headers[CloudflareHeaders.TrueClientIp] = "203.0.113.50";
        }

        (await strict.SendAsync(EdgeIpv4, TrueClientOnly, cancellationToken: AbortToken))
            .Connection.RemoteIpAddress.Should()
            .Be(IPAddress.Parse(EdgeIpv4));
        (await optedIn.SendAsync(EdgeIpv4, TrueClientOnly, cancellationToken: AbortToken))
            .Connection.RemoteIpAddress.Should()
            .Be(IPAddress.Parse("203.0.113.50"));
        (await optedIn.SendAsync(EdgeIpv4, Both, cancellationToken: AbortToken))
            .Connection.RemoteIpAddress.Should()
            .Be(IPAddress.Parse("203.0.113.7"));
        // A CF-Connecting-IP Cloudflare sent but the app cannot parse never falls through to the weaker header.
        (await optedIn.SendAsync(EdgeIpv4, InvalidConnectingIp, cancellationToken: AbortToken))
            .Connection.RemoteIpAddress.Should()
            .Be(IPAddress.Parse(EdgeIpv4));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"scheme":"ftp"}""")]
    [InlineData("""{"scheme":1}""")]
    [InlineData("""["https"]""")]
    [InlineData("""{"other":"https"}""")]
    public async Task should_keep_the_scheme_when_cf_visitor_is_malformed_or_not_http(string visitor)
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers[CloudflareHeaders.Visitor] = visitor,
            cancellationToken: AbortToken
        );

        context.Request.Scheme.Should().Be("http");
        context.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_scheme_when_cf_visitor_is_oversized_or_absent_even_with_x_forwarded_proto()
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var padded = "{\"scheme\":\"https\",\"pad\":\"" + new string('x', 300) + "\"}";
        var oversized = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers[CloudflareHeaders.Visitor] = padded,
            cancellationToken: AbortToken
        );
        var forwarded = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers["X-Forwarded-Proto"] = "HTTPS",
            cancellationToken: AbortToken
        );

        oversized.Request.Scheme.Should().Be("http");
        forwarded.Request.Scheme.Should().Be("http");
    }

    [Fact]
    public async Task should_verify_topology_b_when_load_balancer_forwarded_headers_precede_cloudflare_proxy()
    {
        var lbIp = IPAddress.Parse("10.0.0.10");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareProxy());

        await using var app = builder.Build();
        app.UseForwardedHeaders(
            new ForwardedHeadersOptions
            {
                ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor,
                ForwardLimit = 1,
                KnownProxies = { lbIp },
            }
        );
        app.UseCloudflareProxy();
        app.Run(static _ => Task.CompletedTask);
        await app.StartAsync(AbortToken);

        var verified = await app.GetTestServer()
            .SendAsync(
                context =>
                {
                    context.Connection.RemoteIpAddress = lbIp;
                    context.Request.Headers["X-Forwarded-For"] = $"203.0.113.10, {EdgeIpv4}";
                    context.Request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.10";
                },
                AbortToken
            );
        var spoofed = await app.GetTestServer()
            .SendAsync(
                context =>
                {
                    context.Connection.RemoteIpAddress = lbIp;
                    context.Request.Headers["X-Forwarded-For"] = "203.0.113.10, 198.51.100.20";
                    context.Request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.10";
                },
                AbortToken
            );

        verified.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
        verified.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.10"));
        spoofed.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
        spoofed.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.20"));
    }

    [Fact]
    public async Task should_read_a_ray_without_a_data_center_mark_tor_exits_and_drop_unparsable_coordinates()
    {
        await using var app = await StartAsync(cancellationToken: AbortToken);

        var context = await app.SendAsync(
            EdgeIpv4,
            request =>
            {
                request.Headers[CloudflareHeaders.Ray] = "8f1a2b3c4d5e6f70";
                request.Headers[CloudflareHeaders.IpCountry] = "T1";
                request.Headers[CloudflareHeaders.IpLatitude] = "north";
                request.Headers[CloudflareHeaders.IpLongitude] = "Infinity";
            },
            cancellationToken: AbortToken
        );

        var cloudflare = context.GetCloudflareRequest()!;
        cloudflare.RayId.Should().Be("8f1a2b3c4d5e6f70");
        cloudflare.Colo.Should().BeNull();
        cloudflare.IsTorExitNode.Should().BeTrue();
        cloudflare.Latitude.Should().BeNull();
        cloudflare.Longitude.Should().BeNull();
    }

    [Fact]
    public async Task should_require_both_a_cloudflare_peer_and_a_current_secret_and_always_remove_the_secret()
    {
        await using var app = await StartAsync(
            options =>
            {
                options.OriginSecretHeader = _SecretHeader;
                options.OriginSecrets = [_Secret, _NextSecret];
            },
            cancellationToken: AbortToken
        );

        async Task<HttpContext> Send(string peer, params string[] secrets) =>
            await app.SendAsync(
                peer,
                request =>
                {
                    if (secrets.Length > 0)
                    {
                        request.Headers[_SecretHeader] = secrets;
                    }
                },
                cancellationToken: AbortToken
            );

        var current = await Send(EdgeIpv4, _Secret);
        var rotated = await Send(EdgeIpv4, _NextSecret);
        var wrong = await Send(EdgeIpv4, _Secret[..^1] + "X");
        var missing = await Send(EdgeIpv4);
        var repeated = await Send(EdgeIpv4, _Secret, _Secret);
        var stranger = await Send(Stranger, _Secret);

        current.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
        rotated.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
        wrong.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
        missing.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
        repeated.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
        stranger.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();

        foreach (var context in new[] { current, rotated, wrong, repeated, stranger })
        {
            context.Request.Headers.Should().NotContainKey(_SecretHeader);
        }
    }

    [Fact]
    public async Task should_answer_403_problem_details_to_an_unverified_request_under_origin_lock_and_log_it()
    {
        using var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(
            options => options.RejectUnverifiedRequests = true,
            logs: logs,
            cancellationToken: AbortToken
        );

        var rejected = await app.SendAsync(Stranger, path: "/orders", cancellationToken: AbortToken);
        var verified = await app.SendAsync(EdgeIpv4, path: "/orders", cancellationToken: AbortToken);

        rejected.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        rejected.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        rejected.Response.ContentType.Should().StartWith("application/problem+json");
        verified.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        logs.Messages.Should()
            .ContainSingle(message => message.Contains("Rejected a request to /orders", StringComparison.Ordinal))
            .Which.Should()
            .Contain(Stranger);
    }

    [Fact]
    public async Task should_answer_origin_lock_rejections_with_the_registered_problem_details_creator()
    {
        await using var app = await StartAsync(
            options => options.RejectUnverifiedRequests = true,
            services: static services =>
            {
                services.AddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
                services.AddHeadlessProblemDetails();
            },
            cancellationToken: AbortToken
        );

        var rejected = await app.SendAsync(Stranger, path: "/orders", cancellationToken: AbortToken);

        rejected.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        rejected.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        rejected.Response.ContentType.Should().StartWith("application/problem+json");
        using var body = await JsonDocument.ParseAsync(rejected.Response.Body, cancellationToken: AbortToken);
        body.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status403Forbidden);
        body.RootElement.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.Forbidden);
        body.RootElement.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task should_let_excluded_paths_by_whole_segment_and_bypass_networks_through_origin_lock()
    {
        await using var app = await StartAsync(
            options =>
            {
                options.RejectUnverifiedRequests = true;
                options.BypassNetworks = ["10.0.0.0/8"];
            },
            cancellationToken: AbortToken
        );

        (await app.SendAsync(Stranger, path: "/health", cancellationToken: AbortToken))
            .Response.StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        (await app.SendAsync(Stranger, path: "/HEALTH/live", cancellationToken: AbortToken))
            .Response.StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        (await app.SendAsync(Stranger, path: "/alive", cancellationToken: AbortToken))
            .Response.StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        (await app.SendAsync(Stranger, path: "/health-admin", cancellationToken: AbortToken))
            .Response.StatusCode.Should()
            .Be(StatusCodes.Status403Forbidden);

        var bypassed = await app.SendAsync("10.4.5.6", path: "/orders", cancellationToken: AbortToken);
        bypassed.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        bypassed.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
    }

    [Fact]
    public async Task should_exclude_nothing_when_excluded_paths_is_an_empty_list()
    {
        await using var app = await StartAsync(
            options =>
            {
                options.RejectUnverifiedRequests = true;
                options.ExcludedPaths = [];
            },
            cancellationToken: AbortToken
        );

        (await app.SendAsync(Stranger, path: "/health", cancellationToken: AbortToken))
            .Response.StatusCode.Should()
            .Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task should_tag_the_request_span_with_the_ray_id_and_data_center()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        await using var app = await StartAsync(
            map: static app =>
                app.Run(static context =>
                {
                    context.Items["ray"] = Activity.Current?.GetTagItem(CloudflareTelemetry.RayIdTag);
                    context.Items["colo"] = Activity.Current?.GetTagItem(CloudflareTelemetry.ColoTag);

                    return Task.CompletedTask;
                }),
            cancellationToken: AbortToken
        );

        var context = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers[CloudflareHeaders.Ray] = "8f1a2b3c4d5e6f70-CDG",
            cancellationToken: AbortToken
        );

        context.Items["ray"].Should().Be("8f1a2b3c4d5e6f70");
        context.Items["colo"].Should().Be("CDG");
    }

    [Fact]
    public async Task should_treat_whitespace_only_cf_headers_and_sanitized_empty_ray_as_null()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        await using var app = await StartAsync(
            map: static app =>
                app.Run(static context =>
                {
                    context.Items["ray"] = Activity.Current?.GetTagItem(CloudflareTelemetry.RayIdTag);

                    return Task.CompletedTask;
                }),
            cancellationToken: AbortToken
        );

        var context = await app.SendAsync(
            EdgeIpv4,
            request =>
            {
                request.Headers[CloudflareHeaders.Ray] = "\u202A";
                request.Headers[CloudflareHeaders.IpCountry] = "   ";
                request.Headers[CloudflareHeaders.IpCity] = "   ";
                request.Headers[CloudflareHeaders.Region] = "  ";
                request.Headers[CloudflareHeaders.RegionCode] = " ";
                request.Headers[CloudflareHeaders.PostalCode] = " ";
                request.Headers[CloudflareHeaders.Timezone] = "   ";
            },
            cancellationToken: AbortToken
        );

        var cloudflare = context.GetCloudflareRequest()!;
        cloudflare.IsFromCloudflare.Should().BeTrue();
        cloudflare.RayId.Should().BeNull();
        cloudflare.Colo.Should().BeNull();
        cloudflare.Country.Should().BeNull();
        cloudflare.City.Should().BeNull();
        cloudflare.Region.Should().BeNull();
        cloudflare.RegionCode.Should().BeNull();
        cloudflare.PostalCode.Should().BeNull();
        cloudflare.Timezone.Should().BeNull();
        context.Items["ray"].Should().BeNull();
    }

    [Fact]
    public async Task should_sanitize_and_cap_cf_ray_before_stamping_feature_and_span_tags()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        await using var app = await StartAsync(
            map: static app =>
                app.Run(static context =>
                {
                    context.Items["ray"] = Activity.Current?.GetTagItem(CloudflareTelemetry.RayIdTag);

                    return Task.CompletedTask;
                }),
            cancellationToken: AbortToken
        );

        var longRay = new string('a', 120);
        var context = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers[CloudflareHeaders.Ray] = longRay,
            cancellationToken: AbortToken
        );

        context.GetCloudflareRequest()!.RayId.Should().HaveLength(64);
        context.Items["ray"].Should().BeOfType<string>().Which.Should().HaveLength(64);
    }

    [Fact]
    public async Task should_log_a_warning_when_a_trusted_peer_fails_the_origin_secret_check()
    {
        using var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(
            options =>
            {
                options.RejectUnverifiedRequests = true;
                options.OriginSecretHeader = _SecretHeader;
                options.OriginSecrets = [_Secret];
            },
            logs: logs,
            cancellationToken: AbortToken
        );

        var response = await app.SendAsync(
            EdgeIpv4,
            request => request.Headers[_SecretHeader] = _Secret[..^1] + "X",
            cancellationToken: AbortToken
        );

        response.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        logs.Entries.Should()
            .ContainSingle(entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("origin secret", StringComparison.OrdinalIgnoreCase)
            );
        logs.Messages.Should().NotContain(message => message.Contains(_Secret, StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly Lock _lock = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_lock)
                {
                    return [.. _entries.Select(static e => e.Message)];
                }
            }
        }

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_lock)
                {
                    return [.. _entries];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Headless.Cloudflare", StringComparison.Ordinal)
                ? new Logger(this)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                lock (owner._lock)
                {
                    owner._entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
