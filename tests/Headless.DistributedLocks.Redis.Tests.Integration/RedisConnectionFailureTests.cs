// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
        var unobserved = new List<Exception>();

        void onUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Any(ex => string.Equals(ex.Message, marker, StringComparison.Ordinal)))
            {
                lock (unobserved)
                {
                    unobserved.Add(args.Exception);
                }

                args.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += onUnobserved;

        try
        {
            // when — run the cancelled read in an isolated frame without NSubstitute roots, then collect the task
            var weakTask = await _CancelAndFaultRwReadAsync(operationName, marker);
            _ = await Task.FromResult<WeakReference?>(null);

            for (var i = 0; i < 5 && weakTask.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            weakTask.IsAlive.Should().BeFalse("the abandoned Redis task must be collected to trigger finalization");

            // then
            unobserved.Should().BeEmpty("cancelling an in-flight read must observe late faults on the abandoned task");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> _CancelAndFaultRwReadAsync(string operationName, string marker)
    {
        var tcs = new TaskCompletionSource<WeakReference>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            try
            {
                var stalledStringGet = new TaskCompletionSource<RedisValue>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var stalledHashLength = new TaskCompletionSource<long>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );

                var db = StallingDatabaseProxy.Create(stalledStringGet.Task, stalledHashLength.Task);
                var multiplexer = StallingMultiplexerProxy.Create(db);

                using var scriptsLoader = new HeadlessRedisScriptsLoader(multiplexer);
                var storage = new RedisDistributedReadWriteLockStorage(multiplexer, scriptsLoader);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
                Task pending;
                WeakReference weak;
                switch (operationName)
                {
                    case "ValidateWriteAsync":
                        pending = storage.ValidateWriteAsync("res", "lease1", cts.Token).AsTask();
                        weak = new WeakReference(stalledStringGet.Task);
                        break;
                    case "IsReadLockedAsync":
                        pending = storage.IsReadLockedAsync("res", cts.Token).AsTask();
                        weak = new WeakReference(stalledHashLength.Task);
                        break;
                    case "IsWriteLockedAsync":
                        pending = storage.IsWriteLockedAsync("res", cts.Token).AsTask();
                        weak = new WeakReference(stalledStringGet.Task);
                        break;
                    case "GetReaderCountAsync":
                        pending = storage.GetReaderCountAsync("res", cts.Token).AsTask();
                        weak = new WeakReference(stalledHashLength.Task);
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

                tcs.TrySetResult(weak);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task;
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
