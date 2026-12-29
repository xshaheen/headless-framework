// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisHybridCacheBackplaneUnitTests : TestBase
{
    [Fact]
    public async Task should_observe_faults_on_abandoned_subscribe_and_publish_tasks_when_canceled()
    {
        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var subscribeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingSubscribe = new TaskCompletionSource<ChannelMessageQueue>();
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            var subscriber = Substitute.For<ISubscriber>();
            multiplexer.GetSubscriber(Arg.Any<object?>()).Returns(subscriber);
            subscriber
                .SubscribeAsync(Arg.Any<RedisChannel>(), Arg.Any<CommandFlags>())
                .Returns(_ =>
                {
                    subscribeStarted.TrySetResult();
                    return pendingSubscribe.Task;
                });

            using var services = new ServiceCollection().BuildServiceProvider();
            var backplane = new RedisHybridCacheBackplane(
                new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
                services,
                NullLogger<RedisHybridCacheBackplane>.Instance
            );

            await subscribeStarted.Task.Bounded();
            await backplane.DisposeAsync();

            pendingSubscribe.SetException(abandoned);
            pendingSubscribe = null!;
        });

        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pendingPublish = new TaskCompletionSource<long>();
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            var subscriber = Substitute.For<ISubscriber>();
            multiplexer.GetSubscriber(Arg.Any<object?>()).Returns(subscriber);
            subscriber
                .SubscribeAsync(Arg.Any<RedisChannel>(), Arg.Any<CommandFlags>())
                .Returns(_ => new TaskCompletionSource<ChannelMessageQueue>().Task);
            subscriber
                .PublishAsync(Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
                .Returns(_ => pendingPublish.Task);

            using var services = new ServiceCollection().BuildServiceProvider();
            await using var backplane = new RedisHybridCacheBackplane(
                new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
                services,
                NullLogger<RedisHybridCacheBackplane>.Instance
            );

            using var cts = new CancellationTokenSource();
            var publishTask = backplane
                .PublishAsync(new CacheInvalidationMessage { InstanceId = "n1", Key = "k" }, cts.Token)
                .AsTask();
            await cts.CancelAsync();

            try
            {
                await publishTask;
            }
            catch (OperationCanceledException) { }

            pendingPublish.SetException(abandoned);
            pendingPublish = null!;
        });
    }

    private static async Task _AssertFaultIsObservedAsync(Func<Exception, Task> abandonTask)
    {
        var abandoned = new InvalidOperationException("abandoned");
        var control = new InvalidOperationException("control");
        var unobserved = new ConcurrentQueue<Exception>();

        void collect(object? _, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.Flatten().InnerExceptions)
            {
                unobserved.Enqueue(exception);
            }
        }

        TaskScheduler.UnobservedTaskException += collect;

        try
        {
            await Task.Run(() => abandonTask(abandoned), AbortToken);

            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= collect;
        }

        unobserved.Should().Contain(control).And.NotContain(abandoned);
    }
}
