// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using Headless.Redis;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests;

public sealed class HeadlessConnectionMultiplexerExtensionsTests : TestBase
{
    [Fact]
    public async Task should_observe_faults_on_abandoned_ping_and_probe_tasks_when_canceled()
    {
        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pending = new TaskCompletionSource<TimeSpan>();
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            var database = Substitute.For<IDatabase>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
            database.PingAsync(Arg.Any<CommandFlags>()).Returns(_ => pending.Task);

            using var cts = new CancellationTokenSource();
            var call = multiplexer.PingAsync(cts.Token);
            await cts.CancelAsync();

            try
            {
                await call;
            }
            catch (OperationCanceledException) { }

            pending.SetException(abandoned);
            var weak = new WeakReference(pending.Task);
            pending = null!;
            database = null!;
            multiplexer = null!;
            call = null!;
            return weak;
        });

        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pending = new TaskCompletionSource<TimeSpan>();
            var endpoint = new IPEndPoint(IPAddress.Loopback, 6379);
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            var server = Substitute.For<IServer>();
            multiplexer.GetEndPoints(configuredOnly: true).Returns([endpoint]);
            multiplexer.GetServer(endpoint).Returns(server);
            server.ServerType.Returns(ServerType.Standalone);
            server.PingAsync(Arg.Any<CommandFlags>()).Returns(_ => pending.Task);

            using var cts = new CancellationTokenSource();
            var call = multiplexer.ProbeEndpointsAsync(cts.Token);
            await cts.CancelAsync();

            try
            {
                await call;
            }
            catch (OperationCanceledException) { }

            pending.SetException(abandoned);
            var weak = new WeakReference(pending.Task);
            pending = null!;
            server = null!;
            multiplexer = null!;
            call = null!;
            return weak;
        });

        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pending = new TaskCompletionSource<RedisResult>();
            var endpoint = new IPEndPoint(IPAddress.Loopback, 6379);
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            var server = Substitute.For<IServer>();
            multiplexer.GetEndPoints(configuredOnly: true).Returns([endpoint]);
            multiplexer.GetServer(endpoint).Returns(server);
            server.ServerType.Returns(ServerType.Cluster);
            server.ExecuteAsync("CLUSTER", "INFO").Returns(_ => pending.Task);

            using var cts = new CancellationTokenSource();
            var call = multiplexer.ProbeEndpointsAsync(cts.Token);
            await cts.CancelAsync();

            try
            {
                await call;
            }
            catch (OperationCanceledException) { }

            pending.SetException(abandoned);
            var weak = new WeakReference(pending.Task);
            pending = null!;
            server = null!;
            multiplexer = null!;
            call = null!;
            return weak;
        });
    }

    private static async Task _AssertFaultIsObservedAsync(Func<Exception, Task<WeakReference>> abandonTask)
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

        WeakReference weak;
        try
        {
            weak = await Task.Run(() => abandonTask(abandoned), AbortToken);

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

        weak.IsAlive.Should().BeFalse("abandoned task must be collectible for the unobserved check to prove anything");
        unobserved.Should().Contain(control).And.NotContain(abandoned);
    }
}
