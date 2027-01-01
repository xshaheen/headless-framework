// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Hosting;

[Collection(HostConsoleCollection.Name)]
public sealed class RunHeadlessRetentionTests : TestBase
{
    [Fact]
    public async Task should_exit_2_when_called_without_a_subcommand()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddRetentionTarget<EnabledTarget>(),
            ["retention"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Usage);
        run.StandardError.Should().Contain("subcommand is required").And.Contain("Usage: retention");
    }

    [Fact]
    public async Task should_list_targets_with_enabled_state_without_running_them()
    {
        // given
        var tracker = new CallTracker();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddSingleton(tracker);
                builder.Services.AddRetentionTarget<EnabledTarget>();
                builder.Services.AddRetentionTarget<DisabledTarget>();
            },
            ["retention", "list"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Success);
        tracker.CalledTargets.Should().BeEmpty();
        run.StandardOutput.Should().Contain("enabled.store").And.Contain("Enabled");
        run.StandardOutput.Should().Contain("disabled.store").And.Contain("Disabled");
    }

    [Fact]
    public async Task should_run_only_enabled_targets_on_retention_run()
    {
        // given
        var tracker = new CallTracker();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddSingleton(tracker);
                builder.Services.AddRetentionTarget<EnabledTarget>();
                builder.Services.AddRetentionTarget<DisabledTarget>();
            },
            ["retention", "run"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Success);
        tracker.CalledTargets.Should().Equal("enabled.store");
        run.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded").And.Contain("12");
        run.StandardOutput.Should().Contain("disabled.store").And.Contain("Skipped");
    }

    [Fact]
    public async Task should_run_named_target_even_when_disabled_and_deduplicate_repeated_flags()
    {
        // given
        var tracker = new CallTracker();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddSingleton(tracker);
                builder.Services.AddRetentionTarget<EnabledTarget>();
                builder.Services.AddRetentionTarget<DisabledTarget>();
            },
            ["retention", "run", "-t", "disabled.store", "--target", "DISABLED.STORE"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Success);
        tracker.CalledTargets.Should().Equal("disabled.store");
        run.StandardOutput.Should().Contain("disabled.store").And.Contain("Succeeded").And.Contain("5");
    }

    [Fact]
    public async Task should_exit_2_when_named_target_does_not_exist()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddRetentionTarget<EnabledTarget>(),
            ["retention", "run", "-t", "unknown.store"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Usage);
        run.StandardError.Should().Contain("unknown.store");
    }

    [Fact]
    public async Task should_exit_1_when_any_target_fails_and_still_run_remaining_targets()
    {
        // given
        var tracker = new CallTracker();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddSingleton(tracker);
                builder.Services.AddRetentionTarget<FailingTarget>();
                builder.Services.AddRetentionTarget<EnabledTarget>();
            },
            ["retention", "run"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        tracker.CalledTargets.Should().Equal("enabled.store");
        run.StandardOutput.Should().Contain("failing.store").And.Contain("Failed");
        run.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded");
    }

    [Fact]
    public async Task should_exit_0_when_no_targets_are_registered_and_no_filter_is_given()
    {
        // when
        var run = await HostConsoleRun.RunAsync(_ => { }, ["retention", "list"], AbortToken);

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Success);
        run.StandardError.Should().Contain("No retention targets are registered.");
    }

    [Theory]
    [InlineData("retention", "list", "--timeout", "10")]
    [InlineData("retention", "run", "--timeout", "0")]
    public async Task should_exit_2_on_invalid_options(params string[] args)
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddRetentionTarget<EnabledTarget>(),
            args,
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Usage);
    }

    [Fact]
    public async Task should_print_the_partitions_a_target_dropped_beside_its_row_count()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddRetentionTarget<PartitionDroppingTarget>(),
            ["retention", "run"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Success);
        run.StandardOutput.Should().Contain("partitioned.store").And.Contain("2 whole partition(s) dropped.");
    }

    private sealed class PartitionDroppingTarget : IRetentionTarget
    {
        public string Name => "partitioned.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty with { DroppedPartitionCount = 2 });
    }

    private sealed class CallTracker
    {
        public List<string> CalledTargets { get; } = [];
    }

    private sealed class EnabledTarget(CallTracker? tracker = null) : IRetentionTarget
    {
        public string Name => "enabled.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
        {
            tracker?.CalledTargets.Add(Name);
            return ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 12,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
        }
    }

    private sealed class DisabledTarget(CallTracker? tracker = null) : IRetentionTarget
    {
        public string Name => "disabled.store";
        public bool IsEnabled => false;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
        {
            tracker?.CalledTargets.Add(Name);
            return ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 5,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
        }
    }

    private sealed class FailingTarget : IRetentionTarget
    {
        public string Name => "failing.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Boom");
    }

    [Fact]
    public async Task should_preserve_completed_target_output_and_exit_1_when_timeout_expires()
    {
        // given — first target succeeds immediately; second target blocks until budget token cancels
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddRetentionTarget<EnabledTarget>();
                builder.Services.AddRetentionTarget<SlowTarget>();
            },
            ["retention", "run", "--timeout", "1"],
            AbortToken
        );

        // then — completed target row is still printed alongside the timed-out target row
        run.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        run.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded").And.Contain("12");
        run.StandardOutput.Should().Contain("slow.store").And.Contain("Failed").And.Contain("TimeoutException");
    }

    [Fact]
    public async Task should_isolate_broken_target_in_cli_run_named_run_and_list()
    {
        // bare 'retention run': broken target reports Failed, healthy target still runs
        var runAll = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddRetentionTarget<ThrowingIsEnabledTarget>();
                builder.Services.AddRetentionTarget<EnabledTarget>();
            },
            ["retention", "run"],
            AbortToken
        );

        runAll.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        runAll.StandardOutput.Should().Contain("broken.enabled").And.Contain("Failed");
        runAll.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded").And.Contain("12");

        // targeted 'retention run --target enabled.store': succeeds even while unrelated target throws
        var runNamed = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddRetentionTarget<ThrowingIsEnabledTarget>();
                builder.Services.AddRetentionTarget<EnabledTarget>();
            },
            ["retention", "run", "--target", "enabled.store"],
            AbortToken
        );

        runNamed.ExitCode.Should().Be(HostCommandExitCodes.Success);
        runNamed.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded").And.Contain("12");

        // 'retention list': reports Error row for broken target alongside healthy target
        var list = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddRetentionTarget<ThrowingIsEnabledTarget>();
                builder.Services.AddRetentionTarget<EnabledTarget>();
            },
            ["retention", "list"],
            AbortToken
        );

        list.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        list.StandardOutput.Should().Contain("broken.enabled").And.Contain("Error");
        list.StandardOutput.Should().Contain("enabled.store").And.Contain("Enabled");
    }

    [Fact]
    public async Task should_report_failed_row_instead_of_throwing_when_named_target_fails_di_activation()
    {
        // when — target both a healthy target and a target whose constructor throws
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddRetentionTarget<EnabledTarget>();
                builder.Services.AddRetentionTarget<ThrowingConstructorTarget>();
            },
            ["retention", "run", "--target", "enabled.store", "--target", nameof(ThrowingConstructorTarget)],
            AbortToken
        );

        // then — healthy target row is preserved and broken target reports Failed with its activation exception
        run.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        run.StandardOutput.Should().Contain("enabled.store").And.Contain("Succeeded").And.Contain("12");
        run.StandardOutput.Should()
            .Contain(nameof(ThrowingConstructorTarget))
            .And.Contain("Failed")
            .And.Contain("InvalidOperationException");
    }

    [Fact]
    public async Task should_emit_failure_metrics_when_named_target_times_out()
    {
        // given
        var failureMeasurements = new List<(long Value, string? Target)>();
        var durationOutcomes = new List<(string? Target, string? Outcome)>();

        using var meterFactory = new TestMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                string.Equals(instrument.Meter.Name, RetentionDiagnostics.MeterName, StringComparison.Ordinal)
                && meterFactory.Owns(instrument.Meter)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, measurement, tags, _) =>
            {
                if (string.Equals(instrument.Name, RetentionMetrics.FailuresName, StringComparison.Ordinal))
                {
                    var target = tags.ToArray()
                        .FirstOrDefault(static t =>
                            string.Equals(t.Key, RetentionMetrics.TagTarget, StringComparison.Ordinal)
                        )
                        .Value?.ToString();
                    failureMeasurements.Add((measurement, target));
                }
            }
        );
        listener.SetMeasurementEventCallback<double>(
            (instrument, _, tags, _) =>
            {
                if (string.Equals(instrument.Name, RetentionMetrics.DurationName, StringComparison.Ordinal))
                {
                    var array = tags.ToArray();
                    var target = array
                        .FirstOrDefault(static t =>
                            string.Equals(t.Key, RetentionMetrics.TagTarget, StringComparison.Ordinal)
                        )
                        .Value?.ToString();
                    var outcome = array
                        .FirstOrDefault(static t =>
                            string.Equals(t.Key, RetentionMetrics.TagOutcome, StringComparison.Ordinal)
                        )
                        .Value?.ToString();
                    durationOutcomes.Add((target, outcome));
                }
            }
        );
        listener.Start();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddSingleton<IMeterFactory>(meterFactory);
                builder.Services.AddRetentionTarget<SlowTarget>();
            },
            ["retention", "run", "--target", "slow.store", "--timeout", "1"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(HostCommandExitCodes.Failure);
        run.StandardOutput.Should().Contain("slow.store").And.Contain("Failed").And.Contain("TimeoutException");
        failureMeasurements.Should().ContainSingle().Which.Should().Be((1L, "slow.store"));
        durationOutcomes.Should().ContainSingle().Which.Should().Be(("slow.store", RetentionMetrics.OutcomeFailed));
    }

    private sealed class ThrowingConstructorTarget : IRetentionTarget
    {
        public ThrowingConstructorTarget() => throw new InvalidOperationException("Target DI activation failed.");

        public string Name => "broken.ctor";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty);
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public bool Owns(Meter meter) => _meters.Contains(meter);

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    private sealed class ThrowingIsEnabledTarget : IRetentionTarget
    {
        public string Name => "broken.enabled";
        public bool IsEnabled => throw new InvalidOperationException("Invalid retention options.");

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty);
    }

    private sealed class SlowTarget : IRetentionTarget
    {
        public string Name => "slow.store";
        public bool IsEnabled => true;

        public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return RetentionTargetResult.Empty;
        }
    }
}
