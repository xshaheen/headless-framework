// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests.Workflows;

/// <summary>Runs the workflow waits and typed external signals conformance suite on the in-memory store.</summary>
public sealed class InMemorySignalConformanceTests : TestBase
{
    [Fact]
    public Task outcomes_redelivery_and_post_delete_tombstone() =>
        _RunLiveAsync(JobsSignalScenarios.OutcomesRedeliveryAndPostDeleteTombstoneAsync);

    [Fact]
    public Task signal_timing_matrix_live() => _RunLiveAsync(JobsSignalScenarios.SignalTimingMatrixLiveAsync);

    [Fact]
    public Task signal_after_due_time_before_sweep_times_out_in_place_and_after_closing_returns_closed() =>
        _RunStoppedAsync(
            JobsSignalScenarios.SignalAfterDueTimeBeforeSweepTimesOutInPlaceAndAfterClosingReturnsClosedAsync
        );

    [Fact]
    public Task concurrent_races_signal_vs_timeout_cancel_and_early_reply_vs_enqueue() =>
        _RunLiveAsync(JobsSignalScenarios.ConcurrentRacesSignalVsTimeoutCancelAndEarlyReplyVsEnqueueAsync);

    [Fact]
    public Task crash_recovery_stranded_wait_and_version_mismatch_discard() =>
        _RunStoppedAsync(JobsSignalScenarios.CrashRecoveryStrandedWaitAndVersionMismatchDiscardAsync);

    [Fact]
    public Task graph_topologies_two_waits_leaf_pruned_failed_parent_and_fan_out_join_catch() =>
        _RunLiveAsync(JobsSignalScenarios.GraphTopologiesTwoWaitsLeafPrunedFailedParentAndFanOutJoinCatchAsync);

    [Fact]
    public async Task tenancy_system_targeting_missing_tenant_and_strict_cross_tenant()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.Configure<JobsTenancyOptions>(options =>
                {
                    options.PropagateTenant = true;
                    options.RejectCrossTenantEnqueue = true;
                });
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<SignalTestModule>();
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                    });
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await JobsSignalScenarios.TenancySystemTargetingMissingTenantAndStrictCrossTenantAsync(
                host.Services,
                AbortToken
            );
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task held_reply_outlives_early_reply_lifetime_cap_and_bounded_sweep_and_emits_warning_logs()
    {
        var logSink = new _RecordingLoggerProvider();
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(logSink);
            })
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<SignalTestModule>();
                    jobs.SetSignalEarlyReplyLifetime(TimeSpan.FromMilliseconds(1500));
                    jobs.SetSignalTombstoneRetention(TimeSpan.FromMilliseconds(1500));
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.MaxUnmatchedSignalReplies = 3;
                        scheduler.LeaseDuration = TimeSpan.FromSeconds(1);
                    });
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await JobsSignalScenarios.HeldReplyOutlivesEarlyReplyLifetimeCapAndBoundedSweepAsync(
                host.Services,
                AbortToken
            );

            // Expired unmatched early reply must emit warning EventId 3245.
            logSink.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId == 3245);

            // Version-mismatched early reply discarded on arming must emit warning EventId 3246.
            await JobsSignalScenarios.CrashRecoveryStrandedWaitAndVersionMismatchDiscardAsync(
                host.Services,
                AbortToken
            );
            logSink.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId == 3246);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public Task dashboard_wait_metadata_and_unmatched_replies_list() =>
        _RunStoppedAsync(JobsSignalScenarios.DashboardWaitMetadataAndUnmatchedRepliesListAsync);

    private async Task _RunLiveAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<SignalTestModule>();
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                    });
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunStoppedAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<SignalTestModule>();
                    jobs.ConfigureScheduler(scheduler => scheduler.LeaseDuration = TimeSpan.FromSeconds(1));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class _RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, int EventId, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new _RecordingLogger(Entries);

        public void Dispose() { }

        private sealed class _RecordingLogger(ConcurrentQueue<(LogLevel, int, string)> entries) : ILogger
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
            ) => entries.Enqueue((logLevel, eventId.Id, formatter(state, exception)));
        }
    }
}
