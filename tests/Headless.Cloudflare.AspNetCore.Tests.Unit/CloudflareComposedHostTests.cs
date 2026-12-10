// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Cloudflare;
using Headless.Dashboard;
using Headless.IpGeolocation;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using OpenTelemetry.Trace;

namespace Tests;

/// <summary>
/// One host composed only from the documented registrations, in the documented order: the Cloudflare proxy ahead of
/// <c>UseHeadless()</c>, Cloudflare Access, edge cache headers, request geolocation, and span and log enrichment, so a
/// conflict between any two of them fails here.
/// </summary>
public sealed class CloudflareComposedHostTests : TestBase
{
    private const string _ApplicationName = "Tests.CloudflareComposed";

    // The dashboard names its session cookie after a slug of the application name.
    private const string _SessionCookie = "__Host-headless-dashboard-tests-cloudflarecomposed";
    private const string _ViewPolicy = "dashboard-view";
    private const string _Visitor = "203.0.113.7";
    private const string _Snapshot = "snapshot";

    // Named under the application, so AddHeadless()'s tracing listens to it without an AddSource of its own.
    private static readonly ActivitySource _Source = new(_ApplicationName + ".Endpoints");

    private static readonly IpLocation _VisitorInDatabase = new()
    {
        CountryCode = "EG",
        CountryName = "Egypt",
        City = "Cairo",
        AutonomousSystemNumber = 8452,
        AutonomousSystemOrganization = "TE Data",
    };

    private static readonly IpLocation _StrangerInDatabase = new()
    {
        CountryCode = "NL",
        AutonomousSystemNumber = 1136,
    };

    private static readonly CdnCacheControlOptions _OneMinute = new() { MaxAge = TimeSpan.FromMinutes(1) };

    private readonly FakeTimeProvider _time = CloudflareAccessTestHost.NewTime();
    private readonly AccessSigningKey _key = AccessSigningKey.Rsa("rsa-1");
    private readonly LogCapture _logs = new();

    [Fact]
    public async Task should_serve_an_access_user_through_cloudflare_with_every_feature_applied()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        var ray = _NewRay();
        var token = new AccessToken().Sign(_key.Credentials, _time);

        var context = await _SendAsync(
            app,
            CloudflareProxyTestHost.EdgeIpv4,
            "/me",
            headers =>
            {
                _VerifiedHeaders(headers, ray);
                headers[CloudflareAccessDefaults.HeaderName] = token;
            }
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var snapshot = (Snapshot)context.Items[_Snapshot]!;
        snapshot.RemoteIpAddress.Should().Be(_Visitor);
        snapshot.Scheme.Should().Be("https");
        snapshot.IsFromCloudflare.Should().BeTrue();
        snapshot.IdentityType.Should().Be(CloudflareAccessDefaults.UserIdentityType);
        snapshot.Email.Should().Be("ops@example.com");
        snapshot.RootRayId.Should().Be(ray);
        snapshot.RootColo.Should().Be("CAI");
        snapshot.ChildRayId.Should().Be(ray);
        snapshot.ChildColo.Should().Be("CAI");
        // Cloudflare's country and city win; the database adds the network owner and the country name.
        snapshot.Location.Should().Be(_VisitorInDatabase with { City = "Giza" });

        // An authenticated response is personal: the edge must not store or tag it.
        context.Response.Headers[CloudflareHeaders.CloudflareCdnCacheControl].ToString().Should().Be("no-store");
        context.Response.Headers.Should().NotContainKey(CloudflareHeaders.CacheTag);

        var entry = _logs.Single(ray);
        entry[CloudflareLogEnricher.CfRay].Should().Be(ray);
        entry[CloudflareLogEnricher.CfColo].Should().Be("CAI");
    }

    [Fact]
    public async Task should_let_cloudflare_cache_an_anonymous_public_response_and_locate_its_visitor()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        var ray = _NewRay();

        var context = await _SendAsync(
            app,
            CloudflareProxyTestHost.EdgeIpv4,
            "/catalog",
            headers => _VerifiedHeaders(headers, ray)
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var snapshot = (Snapshot)context.Items[_Snapshot]!;
        snapshot.IsFromCloudflare.Should().BeTrue();
        snapshot.IdentityType.Should().BeNull();
        snapshot.Location.Should().Be(_VisitorInDatabase with { City = "Giza" });
        context.Response.Headers[CloudflareHeaders.CloudflareCdnCacheControl].ToString().Should().Be("max-age=60");
        context.Response.Headers[CloudflareHeaders.CacheTag].ToString().Should().Be("catalog");
    }

    [Fact]
    public async Task should_ignore_every_cloudflare_header_a_direct_client_sends()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        var ray = _NewRay();

        var context = await _SendAsync(
            app,
            CloudflareProxyTestHost.Stranger,
            "/catalog",
            headers =>
            {
                headers[CloudflareHeaders.ConnectingIp] = "1.2.3.4";
                headers[CloudflareHeaders.Ray] = ray + "-CAI";
                headers[CloudflareHeaders.IpCountry] = "US";
                headers[CloudflareHeaders.IpCity] = "Ashburn";
                headers[CloudflareHeaders.Visitor] = """{"scheme":"https"}""";
            }
        );

        var snapshot = (Snapshot)context.Items[_Snapshot]!;
        snapshot.RemoteIpAddress.Should().Be(CloudflareProxyTestHost.Stranger);
        snapshot.Scheme.Should().Be("http");
        snapshot.IsFromCloudflare.Should().BeFalse();
        snapshot.RootRayId.Should().BeNull();
        snapshot.ChildRayId.Should().BeNull();
        // The location is the database's answer for the direct client, never the country it claimed.
        snapshot.Location.Should().Be(_StrangerInDatabase);

        var entry = _logs.Single(ray);
        entry.Should().NotContainKey(CloudflareLogEnricher.CfRay);
        entry.Should().NotContainKey(CloudflareLogEnricher.CfColo);
    }

    [Fact]
    public async Task should_issue_a_dashboard_session_to_an_access_user_signed_in_through_cloudflare()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        var token = new AccessToken().Sign(_key.Credentials, _time);

        var context = await _SendAsync(
            app,
            CloudflareProxyTestHost.EdgeIpv4,
            "/headless/auth/sign-in",
            headers =>
            {
                _VerifiedHeaders(headers, _NewRay());
                headers[CloudflareAccessDefaults.HeaderName] = token;
            },
            query: "?returnUrl=%2Fheadless%2F"
        );

        // The session cookie is Secure, so it is issued only because CF-Visitor made the request https.
        context.Response.StatusCode.Should().Be(StatusCodes.Status302Found);
        SetCookieHeaderValue
            .ParseList([.. context.Response.Headers.SetCookie.OfType<string>()])
            .Should()
            .Contain(cookie => cookie.Name.Value == _SessionCookie && cookie.Secure);
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _key.Dispose();

        return base.DisposeAsyncCore();
    }

    private static string _NewRay() => Guid.NewGuid().ToString("N")[..16];

    private static void _VerifiedHeaders(IHeaderDictionary headers, string ray)
    {
        headers[CloudflareHeaders.ConnectingIp] = _Visitor;
        headers[CloudflareHeaders.Visitor] = """{"scheme":"https"}""";
        headers[CloudflareHeaders.Ray] = ray + "-CAI";
        headers[CloudflareHeaders.IpCountry] = "EG";
        headers[CloudflareHeaders.IpCity] = "Giza";
    }

    private async Task<HttpContext> _SendAsync(
        WebApplication app,
        string peer,
        string path,
        Action<IHeaderDictionary> headers,
        string query = ""
    )
    {
        return await app.GetTestServer()
            .SendAsync(
                context =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                    context.Request.Method = HttpMethods.Get;
                    context.Request.Path = path;
                    context.Request.QueryString = new QueryString(query);
                    headers(context.Request.Headers);
                },
                AbortToken
            );
    }

    private async Task<WebApplication> _StartAsync(HttpMessageHandler certs)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { ApplicationName = _ApplicationName, EnvironmentName = "Test" }
        );
        builder.WebHost.UseTestServer();

        builder.AddHeadless(options => options.OpenApi.Enabled = false);
        builder.Services.AddHeadlessCloudflare(cloudflare =>
            cloudflare.UseCloudflareProxy().UseCloudflareGeolocation()
        );
        builder
            .Services.AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
            .AddCloudflareAccess(options =>
            {
                options.TeamDomain = CloudflareAccessTestHost.TeamDomain;
                options.AllowedAudiences = [CloudflareAccessTestHost.Audience];
            });
        builder
            .Services.AddAuthorizationBuilder()
            .AddPolicy(
                _ViewPolicy,
                policy =>
                    policy
                        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
                        .RequireClaim(
                            CloudflareAccessDefaults.IdentityTypeClaimType,
                            CloudflareAccessDefaults.UserIdentityType
                        )
            );
        builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddCloudflareInstrumentation());
        builder.Services.AddHeadlessDashboard(dashboard =>
            dashboard.WithHostAuthentication(host => host.ViewPolicy = _ViewPolicy)
        );
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();

        // Test doubles: a local database stand-in, the fake clock the tokens are signed against, the Access key
        // endpoint, and a log sink that sees each entry's enriched tags.
        builder.Services.AddSingleton<IIpGeolocator>(
            new TableGeolocator(
                new Dictionary<IPAddress, IpLocation>
                {
                    [IPAddress.Parse(_Visitor)] = _VisitorInDatabase,
                    [IPAddress.Parse(CloudflareProxyTestHost.Stranger)] = _StrangerInDatabase,
                }
            )
        );
        builder.Services.AddSingleton<TimeProvider>(_time);
        CloudflareAccessTestHost.UseStubCertificates(builder.Services, certs);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_logs);

        var app = builder.Build();
        app.UseCloudflareProxy();
        app.UseHeadless(options => options.UseForwardedHeaders = false);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHeadlessEndpoints();
        app.MapHeadlessDashboard();
        app.MapGet("/me", _Serve)
            .RequireAuthorization()
            .WithCloudflareCacheControl(_OneMinute)
            .WithCloudflareCacheTags("me");
        app.MapGet("/catalog", _Serve).WithCloudflareCacheControl(_OneMinute).WithCloudflareCacheTags("catalog");

        try
        {
            await app.StartAsync(AbortToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private static string _Serve(
        HttpContext context,
        ICloudflareIpLocation location,
        ILogger<CloudflareComposedHostTests> logger
    )
    {
        var root = context.Features.Get<IHttpActivityFeature>()?.Activity;
        using var child = _Source.StartActivity("lookup");
        var cloudflare = context.GetCloudflareRequest();

        context.Items[_Snapshot] = new Snapshot(
            context.Connection.RemoteIpAddress?.ToString(),
            context.Request.Scheme,
            cloudflare?.IsFromCloudflare ?? false,
            context.User.FindFirstValue(CloudflareAccessDefaults.IdentityTypeClaimType),
            context.User.FindFirstValue(ClaimTypes.Email),
            root?.GetTagItem(CloudflareTelemetry.RayIdTag) as string,
            root?.GetTagItem(CloudflareTelemetry.ColoTag) as string,
            child?.GetTagItem(CloudflareTelemetry.RayIdTag) as string,
            child?.GetTagItem(CloudflareTelemetry.ColoTag) as string,
            location.Current
        );

        // The ray the client sent marks the entry, so each test finds its own among every host's.
        var marker = context
            .Request.Headers[CloudflareHeaders.Ray]
            .ToString()
            .Split('-')[0]
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal);
        logger.LogInformation("Served {Marker}", marker);

        return "ok";
    }

    private sealed record Snapshot(
        string? RemoteIpAddress,
        string Scheme,
        bool IsFromCloudflare,
        string? IdentityType,
        string? Email,
        string? RootRayId,
        string? RootColo,
        string? ChildRayId,
        string? ChildColo,
        IpLocation? Location
    );

    private sealed class TableGeolocator(Dictionary<IPAddress, IpLocation> table) : IIpGeolocator
    {
        public IpLocation? Locate(IPAddress address) => table.GetValueOrDefault(address);
    }

    /// <summary>Keeps the tags of every entry an endpoint wrote, the enriched ones included.</summary>
    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<IReadOnlyDictionary<string, string?>> _entries = new();

        public IReadOnlyDictionary<string, string?> Single(string marker) =>
            _entries.Should().ContainSingle(entry => entry.GetValueOrDefault("Marker") == marker).Subject;

        public ILogger CreateLogger(string categoryName) => this;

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
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> tags)
            {
                return;
            }

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);

            foreach (var (key, value) in tags)
            {
                values.TryAdd(key, value?.ToString());
            }

            _entries.Enqueue(values);
        }

        public void Dispose() { }
    }
}
