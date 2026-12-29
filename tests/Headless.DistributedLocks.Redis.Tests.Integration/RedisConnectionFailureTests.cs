// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.DistributedLocks.Redis;
using Headless.Redis;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Tests for Redis connection failure handling in distributed locks.
/// </summary>
public sealed class RedisConnectionFailureTests : TestBase
{
    [Fact]
    public async Task should_throw_when_redis_unavailable_on_insert()
    {
        // given
        var options = ConfigurationOptions.Parse("127.0.0.1:1"); // Port 1: no container can hold it
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 100;
        options.SyncTimeout = 100;

        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(options);
        using var scriptsLoader = new HeadlessRedisScriptsLoader(multiplexer);
        var storage = new RedisDistributedLockStorage(multiplexer, scriptsLoader);

        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var act = () => storage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5)).AsTask();

        // then
        await act.Should().ThrowAsync<RedisConnectionException>();

        await multiplexer.DisposeAsync();
    }

    [Fact]
    public async Task should_throw_when_redis_unavailable_on_remove()
    {
        // given
        var options = ConfigurationOptions.Parse("127.0.0.1:1"); // Port 1: no container can hold it
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 100;
        options.SyncTimeout = 100;

        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(options);
        using var scriptsLoader = new HeadlessRedisScriptsLoader(multiplexer);
        var storage = new RedisDistributedLockStorage(multiplexer, scriptsLoader);

        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var act = () => storage.RemoveIfEqualAsync(key, leaseId).AsTask();

        // then
        await act.Should().ThrowAsync<RedisException>();

        await multiplexer.DisposeAsync();
    }

    [Theory]
    [InlineData("ValidateWriteAsync")]
    [InlineData("IsReadLockedAsync")]
    [InlineData("IsWriteLockedAsync")]
    [InlineData("GetReaderCountAsync")]
    public async Task should_observe_abandoned_redis_task_faults_when_rw_non_scripted_read_cancels_mid_flight(
        string operationName
    )
    {
        // given
        var marker = $"rw-cancel-fault-{operationName}-{Guid.NewGuid():N}";
        var control = new InvalidOperationException($"rw-cancel-control-{operationName}-{Guid.NewGuid():N}");
        var unobserved = new ConcurrentQueue<Exception>();

        void onUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var ex in args.Exception.Flatten().InnerExceptions)
            {
                if (ReferenceEquals(ex, control) || string.Equals(ex.Message, marker, StringComparison.Ordinal))
                {
                    unobserved.Enqueue(ex);
                    args.SetObserved();
                }
            }
        }

        TaskScheduler.UnobservedTaskException += onUnobserved;

        try
        {
            // when — await Task.Run directly so the inner state machine and using blocks exit before GC runs
            var weakTask = await Task.Run(() => _CancelAndFaultRwReadAsync(operationName, marker), AbortToken);

            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            for (var i = 0; i < 20; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

                if (unobserved.Contains(control) && !weakTask.IsAlive)
                {
                    break;
                }

                await Task.Yield();
            }

            weakTask.IsAlive.Should().BeFalse("the abandoned Redis task must be collected to trigger finalization");

            // then
            unobserved.Should().Contain(control);
            unobserved
                .Should()
                .NotContain(
                    ex => string.Equals(ex.Message, marker, StringComparison.Ordinal),
                    "cancelling an in-flight read must observe late faults on the abandoned task"
                );
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> _CancelAndFaultRwReadAsync(string operationName, string marker)
    {
        // Run continuations inline on the pool thread so RedisTaskCancellation's ExecuteSynchronously fault
        // observer runs and detaches before returning instead of staying queued on the ThreadPool during GC.
        TaskCompletionSource<RedisValue>? stalledStringGet = new();
        TaskCompletionSource<long>? stalledHashLength = new();

        IDatabase? db = StallingDatabaseProxy.Create(stalledStringGet.Task, stalledHashLength.Task);
        IConnectionMultiplexer? multiplexer = StallingMultiplexerProxy.Create(db);

        using var scriptsLoader = new HeadlessRedisScriptsLoader(multiplexer);
        RedisDistributedReadWriteLockStorage? storage = new(multiplexer, scriptsLoader);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        Task? pending;
        WeakReference weak;
        switch (operationName)
        {
            case "ValidateWriteAsync":
                pending = storage.ValidateWriteAsync("res", "lease1", cts.Token).AsTask();
                weak = new WeakReference(stalledStringGet.Task, trackResurrection: true);
                break;
            case "IsReadLockedAsync":
                pending = storage.IsReadLockedAsync("res", cts.Token).AsTask();
                weak = new WeakReference(stalledHashLength.Task, trackResurrection: true);
                break;
            case "IsWriteLockedAsync":
                pending = storage.IsWriteLockedAsync("res", cts.Token).AsTask();
                weak = new WeakReference(stalledStringGet.Task, trackResurrection: true);
                break;
            case "GetReaderCountAsync":
                pending = storage.GetReaderCountAsync("res", cts.Token).AsTask();
                weak = new WeakReference(stalledHashLength.Task, trackResurrection: true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operationName));
        }

        await cts.CancelAsync();
        await pending.Awaiting(static t => t).Should().ThrowAsync<OperationCanceledException>();

        if (operationName is "ValidateWriteAsync" or "IsWriteLockedAsync")
        {
            stalledStringGet.TrySetException(new InvalidOperationException(marker));
        }
        else
        {
            stalledHashLength.TrySetException(new InvalidOperationException(marker));
        }

        stalledStringGet = null;
        stalledHashLength = null;
        db = null;
        multiplexer = null;
        storage = null;
        pending = null;

        return weak;
    }

#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type at runtime.
    private class StallingDatabaseProxy : System.Reflection.DispatchProxy
    {
        private Task<RedisValue> _stringGet = null!;
        private Task<long> _hashLength = null!;

        public static IDatabase Create(Task<RedisValue> stringGet, Task<long> hashLength)
        {
            var proxy = Create<IDatabase, StallingDatabaseProxy>();
            var instance = (StallingDatabaseProxy)(object)proxy;
            instance._stringGet = stringGet;
            instance._hashLength = hashLength;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IDatabase.StringGetAsync) => _stringGet,
                nameof(IDatabase.HashLengthAsync) => _hashLength,
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
        }
    }

    private class StallingMultiplexerProxy : System.Reflection.DispatchProxy
    {
        private IDatabase _db = null!;

        public static IConnectionMultiplexer Create(IDatabase db)
        {
            var proxy = Create<IConnectionMultiplexer, StallingMultiplexerProxy>();
            ((StallingMultiplexerProxy)(object)proxy)._db = db;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IConnectionMultiplexer.GetDatabase) => _db,
                _ => null,
            };
        }
    }
#pragma warning restore CA1852
}
