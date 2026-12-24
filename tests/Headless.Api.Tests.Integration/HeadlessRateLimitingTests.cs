// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Threading.RateLimiting;
using Headless;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class HeadlessRateLimitingTests : TestBase
{
    [Fact]
    public async Task should_reject_over_limit_request_with_problem_details_retry_after_and_no_store()
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var admitted = await client.GetAsync("/data", AbortToken);

        // when
        using var rejected = await client.GetAsync("/data", AbortToken);

        // then
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        rejected.Headers.CacheControl!.NoStore.Should().BeTrue();
        var retryAfter = rejected.Headers.RetryAfter!.Delta!.Value;
        retryAfter
            .Should()
            .BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1))
            .And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));

        using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status429TooManyRequests);
        body.RootElement.GetProperty("retryAfter").GetInt32().Should().Be((int)retryAfter.TotalSeconds);
        body.RootElement.TryGetProperty("limit", out _).Should().BeFalse();
        body.RootElement.TryGetProperty("windowSeconds", out _).Should().BeFalse();
        body.RootElement.GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(ApiResultErrorCodes.RateLimitExceeded);
    }

    [Fact]
    public async Task should_include_quota_metadata_when_the_rejecting_limiter_publishes_it()
    {
        // given
        await using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
            RateLimitPartition.Get("quota", static _ => new RejectingQuotaLimiter(
                limit: 10,
                window: TimeSpan.FromMinutes(2),
                retryAfter: TimeSpan.FromSeconds(45)
            ))
        );
        await using var app = await _CreateAppAsync(limiter);
        using var client = _CreateClient(app);

        // when
        using var rejected = await client.GetAsync("/data", AbortToken);

        // then
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(45));

        using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status429TooManyRequests);
        body.RootElement.GetProperty("retryAfter").GetInt32().Should().Be(45);
        body.RootElement.GetProperty("limit").GetInt32().Should().Be(10);
        body.RootElement.GetProperty("windowSeconds").GetInt32().Should().Be(120);
        body.RootElement.GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(ApiResultErrorCodes.RateLimitExceeded);
    }

    [Fact]
    public async Task should_send_the_wait_a_sliding_window_publishes_as_retry_after()
    {
        // given
        await using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
            RateLimitPartition.GetSlidingWindowLimiter("all", _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 1,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 4,
                QueueLimit = 0,
            })
        );
        await using var app = await _CreateAppAsync(limiter);
        using var client = _CreateClient(app);
        using var admitted = await client.GetAsync("/data", AbortToken);

        // when
        using var rejected = await client.GetAsync("/data", AbortToken);

        // then - the one permit comes back when the whole window has passed, so the one-second fallback, or the
        // 15 seconds of one segment, would send the caller back too early
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var retryAfter = rejected.Headers.RetryAfter!.Delta!.Value;
        retryAfter.Should().BeGreaterThan(TimeSpan.FromSeconds(15)).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));

        using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("retryAfter").GetInt32().Should().Be((int)retryAfter.TotalSeconds);
    }

    [Fact]
    public async Task should_never_rate_limit_health_and_alive_endpoints()
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 3; i++)
        {
            using var health = await client.GetAsync("/health", AbortToken);
            using var alive = await client.GetAsync("/alive", AbortToken);
            statuses.Add(health.StatusCode);
            statuses.Add(alive.StatusCode);
        }

        // then
        statuses.Should().AllSatisfy(status => status.Should().Be(HttpStatusCode.OK));
    }

    // One permit per minute for every request, so the second request to any limited endpoint is rejected.
    private async Task<WebApplication> _CreateAppAsync(PartitionedRateLimiter<HttpContext>? globalLimiter = null)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        builder.Services.AddAuthentication();
        builder.Services.AddRateLimiter(options =>
        {
            options.UseHeadlessProblemDetails();
            options.GlobalLimiter = globalLimiter
                ?? PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                    RateLimitPartition.GetFixedWindowLimiter("all", _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 1,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    })
                );
        });

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        app.UseRateLimiter();
        app.MapHeadlessEndpoints();
        app.MapGet("/data", () => Results.Ok(new { Value = "test" }));

        await app.StartAsync(AbortToken);
        return app;
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    private sealed class RejectingQuotaLimiter(int limit, TimeSpan window, TimeSpan retryAfter) : RateLimiter
    {
        private readonly RateLimitLease _rejected = new QuotaLease(limit, window, retryAfter);

        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => _rejected;

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(
            int permitCount,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(_rejected);

        private sealed class QuotaLease(int limit, TimeSpan window, TimeSpan retryAfter) : RateLimitLease
        {
            public override bool IsAcquired => false;

            public override IEnumerable<string> MetadataNames =>
                [
                    MetadataName.RetryAfter.Name,
                    HeadlessRateLimitMetadata.Limit.Name,
                    HeadlessRateLimitMetadata.Window.Name,
                ];

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                if (string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
                {
                    metadata = retryAfter;
                    return true;
                }

                if (string.Equals(metadataName, HeadlessRateLimitMetadata.Limit.Name, StringComparison.Ordinal))
                {
                    metadata = limit;
                    return true;
                }

                if (string.Equals(metadataName, HeadlessRateLimitMetadata.Window.Name, StringComparison.Ordinal))
                {
                    metadata = window;
                    return true;
                }

                metadata = null;
                return false;
            }
        }
    }
}
