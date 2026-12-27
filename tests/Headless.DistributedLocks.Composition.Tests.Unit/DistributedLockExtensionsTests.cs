// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DistributedLockExtensionsTests : TestBase
{
    [Fact]
    public async Task should_release_handle_through_provider()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        distributedLock.Resource.Returns("resource");
        distributedLock.LeaseId.Returns("lock-id");
        provider.ReleaseAsync("resource", "lock-id", AbortToken).Returns(Task.CompletedTask);

        // when
        await provider.ReleaseAsync(distributedLock, AbortToken);

        // then
        await distributedLock.DidNotReceive().ReleaseAsync();
        await provider.Received(1).ReleaseAsync("resource", "lock-id", AbortToken);
    }

    [Fact]
    public async Task should_return_provider_renewal_result_for_handle_renewal()
    {
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        var timeUntilExpires = TimeSpan.FromMinutes(5);
        distributedLock.Resource.Returns("resource");
        distributedLock.LeaseId.Returns("lock-id");
        provider.RenewAsync("resource", "lock-id", timeUntilExpires, AbortToken).Returns(Task.FromResult(false));

        var result = await provider.RenewAsync(distributedLock, timeUntilExpires, AbortToken);

        result.Should().BeFalse();
        await provider.Received(1).RenewAsync("resource", "lock-id", timeUntilExpires, AbortToken);
    }

    [Fact]
    public async Task should_return_false_when_lock_not_acquired()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(null));

        var workExecuted = false;

        // when
        var result = await provider.TryUsingAsync(
            "resource",
            () =>
            {
                workExecuted = true;
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeFalse();
        workExecuted.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_true_and_execute_work_when_lock_acquired()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();

        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));

        var workExecuted = false;

        // when
        var result = await provider.TryUsingAsync(
            "resource",
            () =>
            {
                workExecuted = true;
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeTrue();
        workExecuted.Should().BeTrue();
        // TryUsingAsync uses `await using` so DisposeAsync is invoked (which drains the lease
        // monitor and then releases the storage row). Asserting on DisposeAsync rather than
        // ReleaseAsync because the extension no longer calls ReleaseAsync directly.
        await distributedLock.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_pass_parameters_to_try_acquire()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();

        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));

        const string resource = "test-resource";
        var timeUntilExpires = TimeSpan.FromMinutes(10);
        var acquireTimeout = TimeSpan.FromSeconds(5);
        var cancellationToken = AbortToken;

        // when
        await provider.TryUsingAsync(
            resource,
            () => Task.CompletedTask,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = timeUntilExpires,
                AcquireTimeout = acquireTimeout,
                ReleaseOnDispose = false,
            },
            cancellationToken
        );

        // then
        await provider
            .Received(1)
            .TryAcquireAsync(
                resource,
                Arg.Is<DistributedLockAcquireOptions?>(o =>
                    o != null
                    && o.TimeUntilExpires == timeUntilExpires
                    && o.AcquireTimeout == acquireTimeout
                    && o.ReleaseOnDispose
                    && o.Monitoring == LockMonitoringMode.None
                ),
                cancellationToken
            );
    }

    [Fact]
    public async Task should_pass_monitor_flags_and_link_handle_lost_token_into_work()
    {
        // given - a real provider-built handle is needed to flow CanObserveLoss/LostToken.
        // Stub with NSubstitute returning a Substitute-backed IDistributedLease whose CanObserveLoss
        // is true and LostToken is a CTS we control. Verify the work delegate receives a
        // linked token that becomes cancelled when LostToken fires.
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        using var leaseLostCts = new CancellationTokenSource();
        distributedLock.CanObserveLoss.Returns(true);
        distributedLock.LostToken.Returns(leaseLostCts.Token);

        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));

        var observedToken = CancellationToken.None;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        var task = provider.TryUsingAsync(
            "resource",
            async ct =>
            {
                observedToken = ct;
                started.SetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) { }
            },
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );

        await started.Task.Bounded();
        await leaseLostCts.CancelAsync();
        var result = await task.Bounded();

        // then
        result.Should().BeTrue();
        observedToken.CanBeCanceled.Should().BeTrue();
        observedToken.IsCancellationRequested.Should().BeTrue();
        await provider
            .Received(1)
            .TryAcquireAsync(
                "resource",
                Arg.Is<DistributedLockAcquireOptions?>(o =>
                    o != null && o.Monitoring == LockMonitoringMode.Monitor && o.ReleaseOnDispose
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_throw_when_release_extension_provider_is_null()
    {
        // given
        IDistributedLock provider = null!;
        var distributedLock = Substitute.For<IDistributedLease>();

        // when
        var act = async () => await provider.ReleaseAsync(distributedLock, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("provider");
    }

    [Fact]
    public async Task should_validate_null_arguments_on_release_renew_and_try_using_extensions()
    {
        // given
        IDistributedLock nullProvider = null!;
        var provider = Substitute.For<IDistributedLock>();
        var lease = Substitute.For<IDistributedLease>();

        // when / then
        await FluentActions
            .Awaiting(() => provider.ReleaseAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("distributedLock");
        await FluentActions
            .Awaiting(() => nullProvider.RenewAsync(lease, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("provider");
        await FluentActions
            .Awaiting(() => provider.RenewAsync(null!, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("distributedLock");

        await FluentActions
            .Awaiting(() => nullProvider.TryUsingAsync("res", () => Task.CompletedTask, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("provider");
        await FluentActions
            .Awaiting(() => provider.TryUsingAsync("res", (Func<Task>)null!, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("work");
        await FluentActions
            .Awaiting(() =>
                nullProvider.TryUsingAsync("res", 1, _ => Task.CompletedTask, cancellationToken: AbortToken)
            )
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("provider");
        await FluentActions
            .Awaiting(() => provider.TryUsingAsync("res", 1, (Func<int, Task>)null!, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("work");
        await FluentActions
            .Awaiting(() => nullProvider.TryUsingAsync("res", _ => Task.CompletedTask, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("provider");
        await FluentActions
            .Awaiting(() =>
                provider.TryUsingAsync("res", (Func<CancellationToken, Task>)null!, cancellationToken: AbortToken)
            )
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("work");
        await FluentActions
            .Awaiting(() =>
                nullProvider.TryUsingAsync("res", 1, (_, _) => Task.CompletedTask, cancellationToken: AbortToken)
            )
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("provider");
        await FluentActions
            .Awaiting(() =>
                provider.TryUsingAsync(
                    "res",
                    1,
                    (Func<int, CancellationToken, Task>)null!,
                    cancellationToken: AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("work");

        await provider.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_pass_state_to_async_state_work_and_dispose_handle()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));
        var observedState = 0;

        // when — the TState overload avoids a closure; the state must flow into the work delegate
        var result = await provider.TryUsingAsync(
            "resource",
            42,
            state =>
            {
                observedState = state;
                return Task.CompletedTask;
            },
            options: null,
            AbortToken
        );

        // then
        result.Should().BeTrue();
        observedState.Should().Be(42);
        await distributedLock.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_not_run_async_state_work_when_lock_not_acquired()
    {
        // given
        var provider = Substitute.For<IDistributedLock>();
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(null));
        var workExecuted = false;

        // when
        var result = await provider.TryUsingAsync(
            "resource",
            42,
            _ =>
            {
                workExecuted = true;
                return Task.CompletedTask;
            },
            options: null,
            AbortToken
        );

        // then
        result.Should().BeFalse();
        workExecuted.Should().BeFalse();
    }

    [Fact]
    public async Task should_link_lost_token_into_async_state_work_when_loss_observable()
    {
        // given — a monitored handle whose LostToken we control; the state+token overload must
        // hand the work a token linked to lease loss, exactly like the stateless overload.
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        using var leaseLostCts = new CancellationTokenSource();
        distributedLock.CanObserveLoss.Returns(true);
        distributedLock.LostToken.Returns(leaseLostCts.Token);
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));

        var observedState = 0;
        var observedToken = CancellationToken.None;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        var task = provider.TryUsingAsync(
            "resource",
            42,
            async (state, ct) =>
            {
                observedState = state;
                observedToken = ct;
                started.SetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) { }
            },
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );

        await started.Task.Bounded();
        await leaseLostCts.CancelAsync();
        var result = await task.Bounded();

        // then
        result.Should().BeTrue();
        observedState.Should().Be(42);
        observedToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_pass_bare_caller_token_when_loss_not_observable()
    {
        // given — an unmonitored handle (CanObserveLoss = false); the token-receiving overload
        // must pass the caller's token through unchanged instead of allocating a linked source.
        var provider = Substitute.For<IDistributedLock>();
        var distributedLock = Substitute.For<IDistributedLease>();
        distributedLock.CanObserveLoss.Returns(false);
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(distributedLock));

        var callerToken = AbortToken;
        var observedToken = CancellationToken.None;

        // when
        var result = await provider.TryUsingAsync(
            "resource",
            ct =>
            {
                observedToken = ct;
                return Task.CompletedTask;
            },
            options: null,
            callerToken
        );

        // then
        result.Should().BeTrue();
        observedToken.Should().Be(callerToken);
    }

    [Fact]
    public void should_expose_no_lock_operation_that_takes_work_returning_void()
    {
        // given - a void delegate also accepts a call that returns Task or ValueTask, and drops the result: the lock
        // would be released while the work still runs
        Type[] lockContracts =
        [
            typeof(IDistributedLock),
            typeof(IDistributedReadWriteLock),
            typeof(IDistributedSemaphore),
            typeof(IDistributedSemaphoreProvider),
        ];

        // when
        var work = typeof(DistributedLockExtensions)
            .Assembly.GetExportedTypes()
            .SelectMany(static type =>
                type.GetMethods(
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )
            )
            .Where(method => method.GetParameters().Any(parameter => lockContracts.Contains(parameter.ParameterType)))
            .SelectMany(static method =>
                method
                    .GetParameters()
                    .Where(static parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType))
                    .Select(parameter =>
                        (
                            Method: method.ToString(),
                            Returns: parameter.ParameterType.GetMethod(nameof(Action.Invoke))!.ReturnType
                        )
                    )
            )
            .ToList();

        // then
        work.Should().NotBeEmpty();
        work.Should().NotContain(static item => item.Returns == typeof(void));
    }

    [Fact]
    public Task should_hold_lock_until_async_lambda_completes()
    {
        return _AssertHeldUntilWorkCompletesAsync(
            static (locks, work, options, token) =>
                locks.TryUsingAsync(
                    "resource",
                    async () =>
                    {
                        await Task.Yield();
                        await work.RunAsync();
                    },
                    options,
                    token
                )
        );
    }

    [Fact]
    public Task should_hold_lock_until_method_group_task_completes()
    {
        return _AssertHeldUntilWorkCompletesAsync(
            static (locks, work, options, token) => locks.TryUsingAsync("resource", work.RunAsync, options, token)
        );
    }

    [Fact]
    public Task should_hold_lock_until_token_work_completes()
    {
        return _AssertHeldUntilWorkCompletesAsync(
            static (locks, work, options, token) =>
                locks.TryUsingAsync("resource", _ => work.RunAsync(), options, token)
        );
    }

    [Fact]
    public Task should_hold_lock_until_state_work_completes()
    {
        return _AssertHeldUntilWorkCompletesAsync(
            static (locks, work, options, token) =>
                locks.TryUsingAsync("resource", work, static state => state.RunAsync(), options, token)
        );
    }

    [Fact]
    public Task should_hold_lock_until_state_and_token_work_completes()
    {
        return _AssertHeldUntilWorkCompletesAsync(
            static (locks, work, options, token) =>
                locks.TryUsingAsync("resource", work, static (state, _) => state.RunAsync(), options, token)
        );
    }

    [Fact]
    public async Task should_release_lock_and_surface_exception_when_work_throws()
    {
        // given
        await using var services = _CreateInMemoryServices();
        var locks = services.GetRequiredService<IDistributedLock>();

        // when
        var act = () =>
            locks.TryUsingAsync(
                "resource",
                static async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("work failed");
                },
                _WorkOptions,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("work failed");
        await using var next = await locks.TryAcquireAsync("resource", _TryOnceOptions, AbortToken);
        next.Should().NotBeNull();
    }

    private static readonly DistributedLockAcquireOptions _WorkOptions = new()
    {
        TimeUntilExpires = TimeSpan.FromMinutes(5),
    };

    private static readonly DistributedLockAcquireOptions _TryOnceOptions = new() { AcquireTimeout = TimeSpan.Zero };

    private static async Task _AssertHeldUntilWorkCompletesAsync(
        Func<IDistributedLock, SuspendedWork, DistributedLockAcquireOptions, CancellationToken, Task<bool>> tryUsing
    )
    {
        // given
        await using var services = _CreateInMemoryServices();
        var locks = services.GetRequiredService<IDistributedLock>();
        var work = new SuspendedWork();

        // when
        var run = tryUsing(locks, work, _WorkOptions, AbortToken);
        await work.Started.Bounded();
        await using var whileRunning = await locks.TryAcquireAsync("resource", _TryOnceOptions, AbortToken);
        work.Complete();
        var result = await run.Bounded();
        await using var afterwards = await locks.TryAcquireAsync("resource", _TryOnceOptions, AbortToken);

        // then
        whileRunning.Should().BeNull();
        result.Should().BeTrue();
        afterwards.Should().NotBeNull();
    }

    private static ServiceProvider _CreateInMemoryServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());

        return services.BuildServiceProvider();
    }

    private sealed class SuspendedWork
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Complete() => _completed.TrySetResult();

        public Task RunAsync()
        {
            _started.TrySetResult();

            return _completed.Task;
        }
    }
}
