// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Warmup;

public sealed class WarmupRunnerTests : TestBase
{
    [Fact]
    public async Task should_start_the_host_without_waiting_and_report_unready_until_a_gating_warmup_finishes()
    {
        // given
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = _BuildHost(services => services.AddWarmup(_ => new BlockingWarmup("Cache", gate.Task)));

        // when
        await host.StartAsync(AbortToken);

        // then
        var before = await _CheckAsync(host.Services);
        before.Status.Should().Be(HealthStatus.Unhealthy);
        before.Exception!.Message.Should().Contain("Cache");
        _Runner(host).IsInitialized.Should().BeFalse();

        gate.SetResult();
        await _Runner(host).WaitForInitializationAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Healthy);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_retry_a_failed_warmup_and_report_its_last_error_meanwhile()
    {
        // given
        var warmup = new FlakyWarmup("Store", failures: 1);
        using var failure = new WarmupFailureSignal();
        using var host = _BuildHost(services =>
        {
            services.AddWarmup(_ => warmup);
            services.AddSingleton<ILoggerProvider>(failure);
        });

        // when
        await host.StartAsync(AbortToken);
        await warmup.FirstFailure.Bounded();

        // The runner records the error just after the attempt returns and logs it right after, so read it then.
        await failure.Recorded.Bounded();
        var meanwhile = await _CheckAsync(host.Services);

        await _Runner(host).WaitForInitializationAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        _HasError(meanwhile).Should().BeTrue("the health check must name the last error before the retry succeeds");
        meanwhile.Exception!.Message.Should().Contain("Store (last error: The store is not reachable yet.)");
        warmup.Attempts.Should().Be(2);
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Healthy);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_be_ready_while_a_warmup_that_does_not_gate_readiness_still_runs()
    {
        // given
        var never = new TaskCompletionSource();
        using var host = _BuildHost(services =>
            services.AddWarmup(_ => new BlockingWarmup("Optional", never.Task) { Gates = false })
        );

        // when
        await host.StartAsync(AbortToken);
        await _Runner(host).WaitForInitializationAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Healthy);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_cancel_a_running_warmup_and_stop_cleanly_when_the_host_stops()
    {
        // given
        var never = new TaskCompletionSource();
        var warmup = new BlockingWarmup("Endless", never.Task);
        using var host = _BuildHost(services => services.AddWarmup(_ => warmup));
        await host.StartAsync(AbortToken);
        await warmup.Started.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        var act = () => host.StopAsync(AbortToken);

        // then
        await act.Should().CompleteWithinAsync(TimeSpan.FromSeconds(10));
        warmup.Canceled.Should().BeTrue();
    }

    [Fact]
    public void should_register_the_runner_and_one_ready_check_tagged_host_state_however_often_warmups_are_added()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddWarmup<CountingWarmup>();
        services.AddWarmup<CountingWarmup>();
        services.AddWarmup(_ => new BlockingWarmup("Other", Task.CompletedTask));
        using var provider = services.BuildServiceProvider();

        // then
        services.Count(d => d.ServiceType == typeof(IWarmup)).Should().Be(2);
        var registration = provider
            .GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Should()
            .ContainSingle(r => r.Name == HeadlessHealthCheckNames.Warmup)
            .Which;
        registration.Tags.Should().Contain([HeadlessHealthCheckTags.Ready, HeadlessHealthCheckTags.HostState]);
    }

    [Fact]
    public async Task should_complete_the_wait_at_once_when_the_host_registers_no_warmup()
    {
        // given
        using var host = _BuildHost(_ => { });
        await host.StartAsync(AbortToken);

        // when
        var wait = () => host.Services.WaitForWarmupAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(1), AbortToken);

        // then
        await wait.Should().NotThrowAsync();
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_complete_the_wait_once_every_gating_warmup_finishes()
    {
        // given
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = _BuildHost(services => services.AddWarmup(_ => new BlockingWarmup("Cache", gate.Task)));
        await host.StartAsync(AbortToken);

        // when
        var wait = host.Services.WaitForWarmupAsync(AbortToken);

        // then
        wait.IsCompleted.Should().BeFalse();
        gate.SetResult();
        await wait.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_cancel_the_wait_naming_each_pending_warmup_and_its_last_error()
    {
        // given
        var never = new TaskCompletionSource();
        var store = new FlakyWarmup("Store", failures: int.MaxValue);
        using var failure = new WarmupFailureSignal();
        using var host = _BuildHost(services =>
        {
            services.AddWarmup(_ => new BlockingWarmup("Cache", never.Task));
            services.AddWarmup(_ => store);
            services.AddSingleton<ILoggerProvider>(failure);
        });
        await host.StartAsync(AbortToken);

        // The bounded wait below tests only the cancellation message, so let the store's first error be recorded
        // first; on a starved thread pool the attempt may not run inside the bound.
        await failure.Recorded.Bounded();

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(1));

        // when
        var wait = () => host.Services.WaitForWarmupAsync(bounded.Token);

        // then
        await wait.Should()
            .ThrowAsync<OperationCanceledException>()
            .WithMessage("The host did not finish warming up: Warming up: Cache; Store (last error: *");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_give_each_warmup_its_own_di_scope_disposed_when_that_warmup_finishes()
    {
        // given
        var slowNever = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource<FastScopedProbe>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondStarted = new TaskCompletionSource<ScopedProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveFastProbes = 0;
        using var host = _BuildHost(services =>
        {
            services.AddScoped(_ => new FastScopedProbe(
                onCreated: () => Interlocked.Increment(ref liveFastProbes),
                onDisposed: () => Interlocked.Decrement(ref liveFastProbes)
            ));
            services.AddScoped<ScopedProbe>();
            services.AddWarmup(sp => new FastScopedWarmup(
                "Fast",
                sp.GetRequiredService<FastScopedProbe>(),
                fastCompleted,
                Task.CompletedTask
            ));
            services.AddWarmup(sp => new SecondScopedWarmup(
                "Slow",
                sp.GetRequiredService<ScopedProbe>(),
                secondStarted,
                slowNever.Task
            )
            {
                Gates = false,
            });
        });

        // when
        await host.StartAsync(AbortToken);
        await _Runner(host).WaitForInitializationAsync(AbortToken).Bounded();
        var fastProbe = await fastCompleted.Task.Bounded();
        var slowProbe = await secondStarted.Task.Bounded();

        // then
        await fastProbe.Disposed.Bounded();
        Volatile
            .Read(ref liveFastProbes)
            .Should()
            .Be(0, "the slow warmup's scope must not hold the fast warmup's scoped dependency");
        slowProbe.IsDisposed.Should().BeFalse("the slow warmup is still running in its own scope");
        slowNever.SetResult();
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_stay_unready_until_all_gating_warmups_with_the_same_name_finish()
    {
        // given
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new WarmupCompletedSignal();
        using var host = _BuildHost(services =>
        {
            services.AddWarmup(_ => new BlockingWarmup("Cache", first.Task));
            services.AddWarmup(_ => new SecondNamedBlockingWarmup("Cache", second.Task));
            services.AddSingleton<ILoggerProvider>(completed);
        });

        // when
        await host.StartAsync(AbortToken);
        first.SetResult();
        await completed.Recorded.Bounded();

        // then
        _Runner(host).IsInitialized.Should().BeFalse();
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Unhealthy);

        second.SetResult();
        await _Runner(host).WaitForInitializationAsync(AbortToken).Bounded();
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Healthy);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_dispose_scoped_dependencies_before_backoff_and_resolve_fresh_scope_on_retry()
    {
        // given — attempt 1 poisons its scoped dependency and throws; retry must get a fresh dependency
        var created = new ConcurrentBag<PoisonableScopedDependency>();
        var firstAttemptFailed = new TaskCompletionSource<PoisonableScopedDependency>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var attemptCounter = new RetryAttemptCounter();
        using var host = _BuildHost(services =>
        {
            services.AddSingleton(attemptCounter);
            services.AddSingleton(firstAttemptFailed);
            services.AddScoped(_ =>
            {
                var dep = new PoisonableScopedDependency();
                created.Add(dep);
                return dep;
            });
            services.AddWarmup<ScopedRetryWarmup>();
        });

        // when
        await host.StartAsync(AbortToken);
        var firstDep = await firstAttemptFailed.Task.Bounded();

        // Attempt 1's scope must be disposed before waiting on back-off, not held open across retries.
        await firstDep.Disposed.Bounded();

        await _Runner(host).WaitForInitializationAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then — 1 planning scope + 2 attempt scopes, all disposed
        attemptCounter.Attempts.Should().Be(2);
        created.Should().HaveCount(3);
        created.Should().OnlyContain(static d => d.IsDisposed);
        created.Count(static d => d.IsPoisoned).Should().Be(1);
        (await _CheckAsync(host.Services)).Status.Should().Be(HealthStatus.Healthy);
        await host.StopAsync(AbortToken);
    }

    private sealed class RetryAttemptCounter
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public int Next() => Interlocked.Increment(ref _attempts);
    }

    private sealed class PoisonableScopedDependency : IDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsPoisoned { get; set; }

        public Task Disposed => _disposed.Task;

        public bool IsDisposed => _disposed.Task.IsCompleted;

        public void Dispose() => _disposed.TrySetResult();
    }

    private sealed class ScopedRetryWarmup(
        PoisonableScopedDependency dependency,
        RetryAttemptCounter counter,
        TaskCompletionSource<PoisonableScopedDependency> firstAttemptFailed
    ) : IWarmup
    {
        public string Name => "ScopedRetry";

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            if (dependency.IsPoisoned)
            {
                return Task.FromException(new InvalidOperationException("Scoped dependency remained poisoned."));
            }

            if (counter.Next() == 1)
            {
                dependency.IsPoisoned = true;
                firstAttemptFailed.TrySetResult(dependency);

                return Task.FromException(new InvalidOperationException("Transient failure on attempt 1."));
            }

            return Task.CompletedTask;
        }
    }

    private static IHost _BuildHost(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        configure(builder.Services);

        return builder.Build();
    }

    private static bool _HasError(HealthReportEntry entry) =>
        entry.Exception?.Message.Contains("last error", StringComparison.Ordinal) == true;

    private static WarmupRunner _Runner(IHost host) => host.Services.GetRequiredService<WarmupRunner>();

    private static async Task<HealthReportEntry> _CheckAsync(IServiceProvider services)
    {
        var report = await services
            .GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(
                r => string.Equals(r.Name, HeadlessHealthCheckNames.Warmup, StringComparison.Ordinal),
                AbortToken
            );

        return report.Entries[HeadlessHealthCheckNames.Warmup];
    }

    private sealed class BlockingWarmup(string name, Task release) : IWarmup
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => name;

        public bool Gates { get; init; } = true;

        public bool GatesReadiness => Gates;

        public Task Started => _started.Task;

        public bool Canceled { get; private set; }

        public async Task WarmUpAsync(CancellationToken cancellationToken)
        {
            _started.TrySetResult();

            try
            {
                await release.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Canceled = true;

                throw;
            }
        }
    }

    private sealed class FlakyWarmup(string name, int failures) : IWarmup
    {
        private readonly TaskCompletionSource _firstFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => name;

        public int Attempts { get; private set; }

        public Task FirstFailure => _firstFailure.Task;

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            Attempts++;

            if (Attempts > failures)
            {
                return Task.CompletedTask;
            }

            _firstFailure.TrySetResult();

            return Task.FromException(new InvalidOperationException("The store is not reachable yet."));
        }
    }

    private sealed class CountingWarmup : IWarmup
    {
        public string Name => "Counting";

        public Task WarmUpAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SecondNamedBlockingWarmup(string name, Task release) : IWarmup
    {
        public string Name => name;

        public Task WarmUpAsync(CancellationToken cancellationToken) => release.WaitAsync(cancellationToken);
    }

    private sealed class FastScopedProbe : IDisposable
    {
        private readonly Action _onDisposed;
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FastScopedProbe(Action onCreated, Action onDisposed)
        {
            _onDisposed = onDisposed;
            onCreated();
        }

        public Task Disposed => _disposed.Task;

        public void Dispose()
        {
            if (_disposed.TrySetResult())
            {
                _onDisposed();
            }
        }
    }

    private sealed class FastScopedWarmup(
        string name,
        FastScopedProbe probe,
        TaskCompletionSource<FastScopedProbe> started,
        Task release
    ) : IWarmup
    {
        public string Name => name;

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult(probe);

            return release.WaitAsync(cancellationToken);
        }
    }

    private sealed class ScopedProbe : IDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => _disposed.Task;

        public bool IsDisposed => _disposed.Task.IsCompleted;

        public void Dispose() => _disposed.TrySetResult();
    }

    private class ScopedWarmup(string name, ScopedProbe probe, TaskCompletionSource<ScopedProbe> started, Task release)
        : IWarmup
    {
        public string Name => name;

        public bool Gates { get; init; } = true;

        public bool GatesReadiness => Gates;

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult(probe);

            return release.WaitAsync(cancellationToken);
        }
    }

    private sealed class SecondScopedWarmup(
        string name,
        ScopedProbe probe,
        TaskCompletionSource<ScopedProbe> started,
        Task release
    ) : ScopedWarmup(name, probe, started, release);

    private sealed class WarmupCompletedSignal : ILoggerProvider
    {
        private readonly TaskCompletionSource _recorded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Recorded => _recorded.Task;

        public ILogger CreateLogger(string categoryName) => new SignalLogger(_recorded);

        public void Dispose() { }

        private sealed class SignalLogger(TaskCompletionSource recorded) : ILogger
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
                if (string.Equals(eventId.Name, "WarmupCompleted", StringComparison.Ordinal))
                {
                    recorded.TrySetResult();
                }
            }
        }
    }
}
