// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;

namespace Tests.Setup;

public sealed class ServiceDefaultsMeterTests : TestBase
{
    [Fact]
    public async Task should_collect_the_application_and_memory_cache_meters_and_no_unrelated_one()
    {
        // given
        var builder = WebApplication.CreateBuilder();
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.RequireUseHeadless = false;
            options.Validation.RequireMapHeadlessEndpoints = false;
            options.Validation.RequireStatusCodesRewriter = false;
            options.OpenApi.Enabled = false;
            options.OpenTelemetry.UseOtlpExporterWhenEndpointConfigured = false;
            // A meter provider without a reader listens to no instrument.
            options.OpenTelemetry.ConfigureMetrics = metrics => metrics.AddReader(new IdleMetricReader());
        });
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication();
        await using var app = builder.Build();
        _ = app.Services.GetRequiredService<MeterProvider>();
        var meterFactory = app.Services.GetRequiredService<IMeterFactory>();
        var applicationName = builder.Environment.ApplicationName;

        // then
        _IsCollected(applicationName + ".Orders").Should().BeTrue();
        _IsCollected("Microsoft.Extensions.Caching.Memory.MemoryCache").Should().BeTrue();
        _IsCollected("Unrelated." + applicationName).Should().BeFalse();

        bool _IsCollected(string meterName) => meterFactory.Create(meterName).CreateCounter<long>("probe").Enabled;
    }

    private sealed class IdleMetricReader : MetricReader;
}
