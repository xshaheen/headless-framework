// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class PostgreSqlSearchHealthCheckTests : TestBase
{
    [Fact]
    public async Task should_register_check_with_default_name_and_empty_tags()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddPostgreSqlSearch();

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = options.Registrations.Should().ContainSingle().Which;

        registration.Name.Should().Be(PostgreSqlSearchHealthChecksExtensions.DefaultName);
        registration.FailureStatus.Should().Be(HealthStatus.Unhealthy);
        registration.Tags.Should().BeEmpty();
        registration.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
        registration.Factory(provider).Should().BeOfType<PostgreSqlSearchHealthCheck>();
    }

    [Fact]
    public async Task should_register_check_with_custom_name_configure_failure_status_tags_and_timeout()
    {
        var services = new ServiceCollection();
        services
            .AddHealthChecks()
            .AddPostgreSqlSearch(
                name: "trigram-search",
                configure: options =>
                {
                    options.Schema = "search";
                    options.RequireArabicSearch();
                    options.RequireFunction("custom_norm", "Café", "cafe", schema: "app");
                },
                failureStatus: HealthStatus.Degraded,
                tags: ["ready", "database"],
                timeout: TimeSpan.FromSeconds(5)
            );

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = options.Registrations.Should().ContainSingle().Which;

        registration.Name.Should().Be("trigram-search");
        registration.FailureStatus.Should().Be(HealthStatus.Degraded);
        registration.Tags.Should().BeEquivalentTo(["ready", "database"]);
        registration.Timeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void should_reject_invalid_registration_arguments()
    {
        var services = new ServiceCollection();
        var builder = services.AddHealthChecks();

        var nullBuilder = () => PostgreSqlSearchHealthChecksExtensions.AddPostgreSqlSearch(null!);
        var blankName = () => builder.AddPostgreSqlSearch(name: "  ");
        var blankSchema = () => builder.AddPostgreSqlSearch(configure: o => o.Schema = "  ");
        var invalidArabicVersion = () =>
            builder.AddPostgreSqlSearch(configure: o => o.RequireArabicSearch((ArabicSearchVersion)999));
        var nothingEnabled = () => builder.AddPostgreSqlSearch(configure: o => o.RequireTrigrams = false);

        nullBuilder.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        blankName.Should().Throw<ArgumentException>().WithParameterName("name");
        blankSchema.Should().Throw<ArgumentException>();
        invalidArabicVersion.Should().Throw<ArgumentOutOfRangeException>();
        nothingEnabled.Should().Throw<ArgumentException>().WithParameterName("configure");
    }

    [Fact]
    public async Task should_report_degraded_when_postgresql_search_is_not_configured()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddPostgreSqlSearch();

        await using var provider = services.BuildServiceProvider();
        var (registration, check) = _Resolve(provider);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, AbortToken);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Be(PostgreSqlSearchHealthCheck.NotConfiguredDescription);
    }

    [Fact]
    public async Task should_report_failure_status_when_search_options_fail_validation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup => setup.UsePostgreSql(options => options.ConnectionString = " "));
        services.AddHealthChecks().AddPostgreSqlSearch(failureStatus: HealthStatus.Degraded);

        await using var provider = services.BuildServiceProvider();
        var (registration, check) = _Resolve(provider);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, AbortToken);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Be(PostgreSqlSearchHealthCheck.OptionsResolutionFailedDescription);
        result.Exception.Should().BeOfType<OptionsValidationException>();
    }

    [Fact]
    public async Task should_report_sanitized_failure_description_when_database_connection_fails()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Port 1 refuses immediately on loopback; the secret password must never appear in Description.
        services.AddHeadlessSearch(setup =>
            setup.UsePostgreSql(
                "Host=127.0.0.1;Port=1;Database=search;Username=postgres;Password=super-secret-value;Timeout=1"
            )
        );
        services.AddHealthChecks().AddPostgreSqlSearch();

        await using var provider = services.BuildServiceProvider();
        var (registration, check) = _Resolve(provider);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, AbortToken);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be(PostgreSqlSearchHealthCheck.ProbeFailedDescription);
        result.Description.Should().NotContain("super-secret-value");
        result.Description.Should().NotContain("127.0.0.1");
        result.Exception.Should().NotBeNull();
    }

    private static (HealthCheckRegistration Registration, IHealthCheck Check) _Resolve(ServiceProvider provider)
    {
        var options = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = options
            .Registrations.Should()
            .ContainSingle(r => r.Name == PostgreSqlSearchHealthChecksExtensions.DefaultName)
            .Which;

        return (registration, registration.Factory(provider));
    }
}
