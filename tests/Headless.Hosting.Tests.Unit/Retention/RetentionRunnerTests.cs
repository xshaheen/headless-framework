// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Retention;

public sealed class RetentionRunnerTests : TestBase
{
    [Fact]
    public async Task should_skip_disabled_targets_in_run_all_and_isolate_failures()
    {
        // given
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<DisabledTarget>();
        services.AddRetentionTarget<FailingTarget>();
        services.AddRetentionTarget<HealthyTarget>();

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeTrue();
        summary.TotalDeletedCount.Should().Be(42);
        summary.Outcomes.Should().HaveCount(3);
        summary
            .Outcomes[0]
            .Should()
            .BeEquivalentTo(
                new
                {
                    Name = "disabled.store",
                    Status = RetentionTargetStatus.Skipped,
                    DeletedCount = 0,
                }
            );
        summary.Outcomes[1].Name.Should().Be("failing.store");
        summary.Outcomes[1].Status.Should().Be(RetentionTargetStatus.Failed);
        summary.Outcomes[1].Error.Should().BeOfType<InvalidOperationException>();
        summary
            .Outcomes[2]
            .Should()
            .BeEquivalentTo(
                new
                {
                    Name = "healthy.store",
                    Status = RetentionTargetStatus.Succeeded,
                    DeletedCount = 42,
                    BatchesExecuted = 2,
                    HasMore = true,
                }
            );
    }

    [Fact]
    public async Task should_run_disabled_target_when_explicitly_named_and_throw_for_unknown_name()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<DisabledTarget>();

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var outcome = await runner.RunAsync("DISABLED.STORE", AbortToken);
        var unknown = async () => await runner.RunAsync("missing.store", AbortToken);

        // then
        outcome.Status.Should().Be(RetentionTargetStatus.Succeeded);
        outcome.DeletedCount.Should().Be(7);
        await unknown.Should().ThrowAsync<ArgumentException>().WithMessage("*missing.store*");
    }

    [Fact]
    public async Task should_resolve_targets_with_scoped_dependencies_under_validate_scopes()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<ScopedStoreDependency>();
        services.AddRetentionTarget<ScopedTarget>();

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var listed = await runner.ListTargetsAsync(AbortToken);
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        listed
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new RetentionTargetInfo { Name = "scoped.store", IsEnabled = true });
        summary.Outcomes.Should().ContainSingle().Which.DeletedCount.Should().Be(1);
    }

    [Fact]
    public void should_deduplicate_repeated_add_retention_target_registrations()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddRetentionTarget<HealthyTarget>();
        services.AddRetentionTarget<HealthyTarget>();

        // then
        services.Count(static d => d.ServiceType == typeof(IRetentionTarget)).Should().Be(1);
    }

    [Fact]
    public async Task should_emit_isolated_metrics_on_dedicated_meter_with_only_low_cardinality_tags()
    {
        // given
        var deletedMeasurements = new List<(long Value, KeyValuePair<string, object?>[] Tags)>();
        var durationMeasurements = new List<(double Value, KeyValuePair<string, object?>[] Tags)>();
        var failureMeasurements = new List<(long Value, KeyValuePair<string, object?>[] Tags)>();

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
                if (string.Equals(instrument.Name, RetentionMetrics.DeletedName, StringComparison.Ordinal))
                {
                    deletedMeasurements.Add((measurement, tags.ToArray()));
                }
                else if (string.Equals(instrument.Name, RetentionMetrics.FailuresName, StringComparison.Ordinal))
                {
                    failureMeasurements.Add((measurement, tags.ToArray()));
                }
            }
        );
        listener.SetMeasurementEventCallback<double>(
            (instrument, measurement, tags, _) =>
            {
                if (string.Equals(instrument.Name, RetentionMetrics.DurationName, StringComparison.Ordinal))
                {
                    durationMeasurements.Add((measurement, tags.ToArray()));
                }
            }
        );
        listener.Start();

        var services = new ServiceCollection();
        services.AddSingleton<IMeterFactory>(meterFactory);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<HealthyTarget>();
        services.AddRetentionTarget<FailingTarget>();

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        await runner.RunAllAsync(AbortToken);

        // then
        deletedMeasurements.Should().ContainSingle();
        deletedMeasurements[0].Value.Should().Be(42);
        deletedMeasurements[0].Tags.Select(static t => t.Key).Should().Equal(RetentionMetrics.TagTarget);
        deletedMeasurements[0].Tags[0].Value.Should().Be("healthy.store");

        failureMeasurements.Should().ContainSingle();
        failureMeasurements[0].Value.Should().Be(1);
        failureMeasurements[0].Tags.Select(static t => t.Key).Should().Equal(RetentionMetrics.TagTarget);
        failureMeasurements[0].Tags[0].Value.Should().Be("failing.store");

        durationMeasurements.Should().HaveCount(2);
        foreach (var (_, tags) in durationMeasurements)
        {
            tags.Select(static t => t.Key).Should().Equal(RetentionMetrics.TagTarget, RetentionMetrics.TagOutcome);
        }
    }

    [Fact]
    public async Task should_report_dropped_partitions_apart_from_deleted_rows()
    {
        // given
        var measurements = new List<(string Instrument, long Value, string? Target)>();
        using var meterFactory = new TestMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (meterFactory.Owns(instrument.Meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                tags.Length.Should().Be(1);
                measurements.Add((instrument.Name, value, tags[0].Value as string));
            }
        );
        listener.Start();

        var services = new ServiceCollection();
        services.AddSingleton<IMeterFactory>(meterFactory);
        services.AddRetentionTarget<PartitionDroppingTarget>();
        await using var provider = services.BuildServiceProvider();

        // when
        var summary = await provider.GetRequiredService<IRetentionRunner>().RunAllAsync(AbortToken);

        // then
        summary.TotalDeletedCount.Should().Be(0);
        summary.Outcomes.Should().ContainSingle().Which.DroppedPartitionCount.Should().Be(2);
        measurements.Should().Equal((RetentionMetrics.PartitionsDroppedName, 2L, "partitioned.store"));
    }

    private sealed class PartitionDroppingTarget : IRetentionTarget
    {
        public string Name => "partitioned.store";

        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty with { DroppedPartitionCount = 2 });
    }

    private sealed class ScopedStoreDependency
    {
        public int Count => 1;
    }

    [Fact]
    public async Task should_isolate_exception_thrown_from_target_is_enabled_property()
    {
        // given
        var services = new ServiceCollection();
        services.AddRetentionTarget<ThrowingIsEnabledTarget>();
        services.AddRetentionTarget<HealthyTarget>();

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeTrue();
        summary.Outcomes.Should().HaveCount(2);
        summary.Outcomes[0].Name.Should().Be("throwing.enabled");
        summary.Outcomes[0].Status.Should().Be(RetentionTargetStatus.Failed);
        summary.Outcomes[1].Name.Should().Be("healthy.store");
        summary.Outcomes[1].Status.Should().Be(RetentionTargetStatus.Succeeded);
        summary.Outcomes[1].DeletedCount.Should().Be(42);
    }

    [Fact]
    public async Task should_rethrow_caller_cancellation_but_isolate_target_internal_operation_canceled_exception()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<InternalTimeoutTarget>();
        services.AddRetentionTarget<HealthyTarget>();

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when: target throws OperationCanceledException without caller cancellation
        var summary = await runner.RunAllAsync(AbortToken);

        // then: isolated as Failed and healthy sibling still runs
        summary.HasFailures.Should().BeTrue();
        summary.Outcomes.Should().HaveCount(2);
        summary.Outcomes[0].Name.Should().Be("timeout.store");
        summary.Outcomes[0].Status.Should().Be(RetentionTargetStatus.Failed);
        summary.Outcomes[0].Error.Should().BeOfType<OperationCanceledException>();
        summary.Outcomes[1].Name.Should().Be("healthy.store");
        summary.Outcomes[1].Status.Should().Be(RetentionTargetStatus.Succeeded);

        // when: caller cancels its own token
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var act = async () => await runner.RunAllAsync(cts.Token);

        // then: caller cancellation propagates instead of being swallowed
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_isolate_throwing_target_constructor_across_run_all_and_named_run()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<ThrowingConstructorTarget>();
        services.AddRetentionTarget<HealthyTarget>();

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);
        var named = await runner.RunAsync("healthy.store", AbortToken);

        // then — broken constructor fails in isolation while healthy target succeeds in both RunAll and RunAsync
        summary.HasFailures.Should().BeTrue();
        summary.Outcomes.Should().HaveCount(2);
        summary.Outcomes[0].Name.Should().Be(nameof(ThrowingConstructorTarget));
        summary.Outcomes[0].Status.Should().Be(RetentionTargetStatus.Failed);
        summary.Outcomes[0].Error.Should().BeOfType<InvalidOperationException>();
        summary.Outcomes[1].Name.Should().Be("healthy.store");
        summary.Outcomes[1].Status.Should().Be(RetentionTargetStatus.Succeeded);
        summary.Outcomes[1].DeletedCount.Should().Be(42);

        named.Status.Should().Be(RetentionTargetStatus.Succeeded);
        named.DeletedCount.Should().Be(42);
    }

    [Fact]
    public async Task should_include_directly_registered_targets_alongside_add_retention_target_registrations()
    {
        // given — mix AddRetentionTarget<T> with direct instance and factory IRetentionTarget registrations
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<HealthyTarget>();
        services.AddSingleton<IRetentionTarget>(new DirectTarget("direct.instance", deletedCount: 9));
        services.AddTransient<IRetentionTarget>(_ => new DirectTarget("direct.factory", deletedCount: 3));

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var listed = await runner.ListTargetsAsync(AbortToken);
        var summary = await runner.RunAllAsync(AbortToken);
        var named = await runner.RunAsync("direct.instance", AbortToken);

        // then — all three targets are discovered once and executed
        listed.Select(static t => t.Name).Should().Equal("healthy.store", "direct.instance", "direct.factory");
        summary.HasFailures.Should().BeFalse();
        summary
            .Outcomes.Select(static o => o.Name)
            .Should()
            .Equal("healthy.store", "direct.instance", "direct.factory");
        summary.TotalDeletedCount.Should().Be(54);
        named.Status.Should().Be(RetentionTargetStatus.Succeeded);
        named.DeletedCount.Should().Be(9);
    }

    [Fact]
    public async Task should_preserve_directly_registered_targets_when_an_add_retention_target_constructor_throws()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<ThrowingConstructorTarget>();
        services.AddSingleton<IRetentionTarget>(new DirectTarget("direct.instance", deletedCount: 9));
        services.AddTransient<IRetentionTarget>(_ => new DirectTarget("direct.factory", deletedCount: 3));

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = (RetentionRunner)provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);
        var named = await runner.RunAsync("direct.instance", AbortToken);
        var probes = await runner.ProbeTargetsAsync(AbortToken);

        // then — throwing AddRetentionTarget<T> must not drop healthy directly-registered targets
        summary.HasFailures.Should().BeTrue();
        summary.Outcomes.Should().HaveCount(3);
        summary.Outcomes[0].Name.Should().Be(nameof(ThrowingConstructorTarget));
        summary.Outcomes[0].Status.Should().Be(RetentionTargetStatus.Failed);
        summary.Outcomes[1].Name.Should().Be("direct.instance");
        summary.Outcomes[1].Status.Should().Be(RetentionTargetStatus.Succeeded);
        summary.Outcomes[1].DeletedCount.Should().Be(9);
        summary.Outcomes[2].Name.Should().Be("direct.factory");
        summary.Outcomes[2].Status.Should().Be(RetentionTargetStatus.Succeeded);
        summary.Outcomes[2].DeletedCount.Should().Be(3);

        named.Status.Should().Be(RetentionTargetStatus.Succeeded);
        named.DeletedCount.Should().Be(9);

        probes.Should().HaveCount(3);
        probes[0].ActivationFailed.Should().BeTrue();
        probes[1].Name.Should().Be("direct.instance");
        probes[1].Error.Should().BeNull();
        probes[2].Name.Should().Be("direct.factory");
        probes[2].Error.Should().BeNull();
    }

    [Fact]
    public async Task should_list_and_run_direct_target_registered_before_add_retention_target_of_same_type()
    {
        // given — direct instance of the same concrete type registered before AddRetentionTarget<SameTypeTarget>()
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IRetentionTarget>(new SameTypeTarget("direct.same", deletedCount: 5));
        services.AddRetentionTarget<SameTypeTarget>();

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var listed = await runner.ListTargetsAsync(AbortToken);
        var summary = await runner.RunAllAsync(AbortToken);

        // then — each distinct registration is listed and executed once
        listed.Select(static t => t.Name).Should().BeEquivalentTo("di.same", "direct.same");
        summary.HasFailures.Should().BeFalse();
        summary.Outcomes.Select(static o => o.Name).Should().BeEquivalentTo("di.same", "direct.same");
        summary.TotalDeletedCount.Should().Be(16);
    }

    private sealed class SameTypeTarget(string name, int deletedCount) : IRetentionTarget
    {
        public SameTypeTarget()
            : this("di.same", deletedCount: 11) { }

        public string Name => name;
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = deletedCount,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
    }

    [Fact]
    public async Task should_dispose_factory_created_direct_targets_and_leave_registered_instances_undisposed()
    {
        var scopedDisposals = 0;
        var singletonDisposals = 0;
        var instanceTarget = new DisposableDirectTarget("instance.store", onDispose: null);

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddRetentionTarget<HealthyTarget>();
        services.AddScoped<IRetentionTarget>(_ => new DisposableDirectTarget("scoped.factory", () =>
            Interlocked.Increment(ref scopedDisposals)
        ));
        services.AddSingleton<IRetentionTarget>(_ => new DisposableDirectTarget("singleton.factory", () =>
            Interlocked.Increment(ref singletonDisposals)
        ));
        services.AddSingleton<IRetentionTarget>(instanceTarget);

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = (RetentionRunner)provider.GetRequiredService<IRetentionRunner>();

        var listed = await runner.ListTargetsAsync(AbortToken);
        listed
            .Select(static t => t.Name)
            .Should()
            .BeEquivalentTo("healthy.store", "scoped.factory", "singleton.factory", "instance.store");
        scopedDisposals.Should().Be(1);
        singletonDisposals.Should().Be(0);
        instanceTarget.Disposed.Should().BeFalse();

        var summary = await runner.RunAllAsync(AbortToken);
        summary.Outcomes.Should().HaveCount(4);
        scopedDisposals.Should().Be(2);
        singletonDisposals.Should().Be(0);
        instanceTarget.Disposed.Should().BeFalse();

        await runner.DisposeAsync();
        singletonDisposals.Should().Be(1);
        instanceTarget.Disposed.Should().BeFalse();
    }

    private sealed class DisposableDirectTarget(string name, Action? onDispose) : IRetentionTarget, IAsyncDisposable
    {
        public string Name => name;
        public bool IsEnabled => true;
        public bool Disposed { get; private set; }

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            onDispose?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DirectTarget(string name, int deletedCount) : IRetentionTarget
    {
        public string Name => name;
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = deletedCount,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
    }

    private sealed class ThrowingConstructorTarget : IRetentionTarget
    {
        public ThrowingConstructorTarget() => throw new InvalidOperationException("Target DI activation failed.");

        public string Name => "broken.ctor";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty);
    }

    private sealed class InternalTimeoutTarget : IRetentionTarget
    {
        public string Name => "timeout.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            throw new OperationCanceledException("Internal provider timeout.");
    }

    private sealed class ThrowingIsEnabledTarget : IRetentionTarget
    {
        public string Name => "throwing.enabled";
        public bool IsEnabled => throw new InvalidOperationException("Options invalid.");

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(RetentionTargetResult.Empty);
    }

    private sealed class ScopedTarget(ScopedStoreDependency dependency) : IRetentionTarget
    {
        public string Name => "scoped.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = dependency.Count,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
    }

    private sealed class DisabledTarget : IRetentionTarget
    {
        public string Name => "disabled.store";
        public bool IsEnabled => false;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 7,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
    }

    private sealed class HealthyTarget : IRetentionTarget
    {
        public string Name => "healthy.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 42,
                    BatchesExecuted = 2,
                    HasMore = true,
                }
            );
    }

    private sealed class FailingTarget : IRetentionTarget
    {
        public string Name => "failing.store";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Store unreachable.");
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
}
