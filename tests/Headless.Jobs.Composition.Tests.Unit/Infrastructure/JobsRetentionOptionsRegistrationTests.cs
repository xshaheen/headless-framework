// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Infrastructure;

/// <summary>How the two <c>ConfigureRetention</c> overloads bind and compose, and which windows are rejected.</summary>
public sealed class JobsRetentionOptionsRegistrationTests
{
    [Fact]
    public void retention_is_off_by_default()
    {
        var options = _Resolve(_ => { });

        options.Succeeded.Should().BeNull();
        options.Failed.Should().BeNull();
        options.CronOccurrenceSucceeded.Should().BeNull();
        options.CronOccurrenceFailed.Should().BeNull();
        options.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void windows_bind_from_the_supplied_configuration_section()
    {
        var options = _Resolve(jobs => jobs.ConfigureRetention(_Section(("Succeeded", "1.00:00:00"))));

        options.Succeeded.Should().Be(TimeSpan.FromDays(1));
        options.Failed.Should().BeNull();
        options.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("CronOccurrenceSucceeded")]
    [InlineData("CronOccurrenceFailed")]
    public void a_cron_occurrence_window_binds_and_turns_retention_on_by_itself(string key)
    {
        var options = _Resolve(jobs => jobs.ConfigureRetention(_Section((key, "15.00:00:00"))));

        options.CronOccurrenceSucceeded.Should().Be(key is "CronOccurrenceSucceeded" ? TimeSpan.FromDays(15) : null);
        options.CronOccurrenceFailed.Should().Be(key is "CronOccurrenceFailed" ? TimeSpan.FromDays(15) : null);
        options.Succeeded.Should().BeNull();
        options.Failed.Should().BeNull();
        options.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void the_last_call_wins()
    {
        var codeLast = _Resolve(jobs =>
            jobs.ConfigureRetention(_Section(("Failed", "15.00:00:00")))
                .ConfigureRetention(retention => retention.Failed = TimeSpan.FromDays(7))
        );
        var configurationLast = _Resolve(jobs =>
            jobs.ConfigureRetention(retention => retention.Failed = TimeSpan.FromDays(7))
                .ConfigureRetention(_Section(("Failed", "15.00:00:00")))
        );

        codeLast.Failed.Should().Be(TimeSpan.FromDays(7));
        configurationLast.Failed.Should().Be(TimeSpan.FromDays(15));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(36_501)]
    public void a_window_outside_the_supported_range_is_rejected(int days)
    {
        var succeeded = () => _Resolve(jobs => jobs.ConfigureRetention(r => r.Succeeded = TimeSpan.FromDays(days)));
        var failed = () => _Resolve(jobs => jobs.ConfigureRetention(r => r.Failed = TimeSpan.FromDays(days)));
        var cronSucceeded = () =>
            _Resolve(jobs => jobs.ConfigureRetention(r => r.CronOccurrenceSucceeded = TimeSpan.FromDays(days)));
        var cronFailed = () =>
            _Resolve(jobs => jobs.ConfigureRetention(r => r.CronOccurrenceFailed = TimeSpan.FromDays(days)));

        succeeded.Should().Throw<OptionsValidationException>();
        failed.Should().Throw<OptionsValidationException>();
        cronSucceeded.Should().Throw<OptionsValidationException>();
        cronFailed.Should().Throw<OptionsValidationException>();
    }

    private static IConfiguration _Section(params (string Key, string Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                values.ToDictionary(
                    static x => "Headless:Jobs:Retention:" + x.Key,
                    static x => (string?)x.Value,
                    StringComparer.Ordinal
                )
            )
            .Build()
            .GetSection("Headless:Jobs:Retention");
    }

    private static JobsRetentionOptions _Resolve(Action<JobsOptionsBuilder<TimeJobEntity, CronJobEntity>> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>(configure);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<JobsRetentionOptions>>().Value;
    }
}
