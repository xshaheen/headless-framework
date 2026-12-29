// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Headless.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

public sealed class HeadlessRedisScriptsLoaderTests : TestBase
{
    [Fact]
    public async Task should_not_load_any_script_when_preload_list_is_empty()
    {
        // given
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        await sut.LoadAsync([], cancellationToken: AbortToken);

        // then
        await server.DidNotReceive().ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_keep_loaded_script_state_per_loader_instance()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        // when
        using var loaded = new HeadlessRedisScriptsLoader(multiplexer);
        await loaded.LoadAsync([script], cancellationToken: AbortToken);
        _ = await loaded.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        using var fresh = new HeadlessRedisScriptsLoader(multiplexer);
        _ = await fresh.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        // then
        await server.Received(2).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_fail_fast_when_no_writable_endpoint_is_available()
    {
        // given
        var (multiplexer, _) = _CreateMultiplexerWithServer(isConnected: false, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        var act = () =>
            sut.LoadAsync([CustomReturnOneScriptDefinition.Instance], cancellationToken: AbortToken).AsTask();

        // then
        var exception = await act.Should()
            .ThrowAsync<RedisConnectionException>()
            .WithMessage("No writable Redis endpoints*");
        _AssertNoWritableEndpointMetadata(exception.Which);
    }

    [Fact]
    public async Task should_preserve_failure_metadata_when_on_demand_load_has_no_writable_endpoint()
    {
        // given
        var (multiplexer, _) = _CreateMultiplexerWithServer(isConnected: false, isReplica: false);
        var db = Substitute.For<IDatabase>();
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        var act = () =>
            sut.EvaluateAsync(
                db,
                CustomReturnOneScriptDefinition.Instance,
                parameters: null,
                cancellationToken: AbortToken
            );

        // then
        var exception = await act.Should()
            .ThrowAsync<RedisConnectionException>()
            .WithMessage("No writable Redis endpoints*");
        _AssertNoWritableEndpointMetadata(exception.Which);
    }

    [Fact]
    public async Task should_skip_replica_and_disconnected_endpoints_when_loading_requested_scripts()
    {
        // given
        RedisScriptDefinition[] scripts =
        [
            CustomReturnOneScriptDefinition.Instance,
            CustomReturnTwoScriptDefinition.Instance,
        ];
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var writableEndpoint = new IPEndPoint(IPAddress.Loopback, 6379);
        var replicaEndpoint = new IPEndPoint(IPAddress.Loopback, 6380);
        var disconnectedEndpoint = new IPEndPoint(IPAddress.Loopback, 6381);
        var writableServer = _CreateServer(isConnected: true, isReplica: false);
        var replicaServer = _CreateServer(isConnected: true, isReplica: true);
        var disconnectedServer = _CreateServer(isConnected: false, isReplica: false);

        multiplexer.GetEndPoints().Returns([writableEndpoint, replicaEndpoint, disconnectedEndpoint]);
        multiplexer.GetServer(writableEndpoint).Returns(writableServer);
        multiplexer.GetServer(replicaEndpoint).Returns(replicaServer);
        multiplexer.GetServer(disconnectedEndpoint).Returns(disconnectedServer);

        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        await sut.LoadAsync(scripts, cancellationToken: AbortToken);

        // then
        await writableServer.Received(scripts.Length).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
        await replicaServer.DidNotReceive().ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
        await disconnectedServer.DidNotReceive().ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_load_requested_script_definitions()
    {
        // given
        RedisScriptDefinition[] scripts =
        [
            CustomReturnOneScriptDefinition.Instance,
            CustomReturnTwoScriptDefinition.Instance,
            CustomReturnThreeScriptDefinition.Instance,
            CustomReturnFourScriptDefinition.Instance,
        ];
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        await sut.LoadAsync(scripts, cancellationToken: AbortToken);

        // then
        await server.Received(scripts.Length).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_only_load_missing_script_definitions_when_bundle_overlaps_loaded_scripts()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var otherScript = CustomReturnTwoScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);
        await sut.LoadAsync([script], cancellationToken: AbortToken);

        // when
        await sut.LoadAsync([script, otherScript], cancellationToken: AbortToken);

        // then
        await server.Received(2).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_dedupe_duplicate_script_definitions_when_loading()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        await sut.LoadAsync([script, script], cancellationToken: AbortToken);

        // then
        await server.Received(1).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_evaluate_any_script_definition_on_demand()
    {
        // given
        var customScript = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        // when
        var result = await sut.EvaluateAsync(db, customScript, parameters: null, cancellationToken: AbortToken);

        // then
        ((int)result).Should().Be(1);
        await server.Received(1).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
        await db.Received(1).ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>());
    }

    [Fact]
    public async Task should_reload_script_after_reset_scripts_clears_loaded_state()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        _ = await sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        // when
        sut.ResetScripts();
        _ = await sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        // then
        await server.Received(2).ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
        await db.Received(2).ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>());
    }

    [Fact]
    public async Task should_not_lose_reset_when_reset_happens_while_loading_missing_script()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var otherScript = CustomReturnTwoScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        var firstOtherScriptLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstOtherScriptLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherScriptLoadCount = 0;

        server
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);

                if (
                    source.Contains("return 2", StringComparison.Ordinal)
                    && Interlocked.Increment(ref otherScriptLoadCount) == 1
                )
                {
                    firstOtherScriptLoadStarted.SetResult();

                    return releaseFirstOtherScriptLoad.Task.ContinueWith(
                        _ => _CreateScriptHash(source),
                        AbortToken,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

                return Task.FromResult(_CreateScriptHash(source));
            });

        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        using var sut = new HeadlessRedisScriptsLoader(multiplexer);
        _ = await sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        // when
        var loadOtherScriptTask = sut.EvaluateAsync(db, otherScript, parameters: null, cancellationToken: AbortToken);
        await firstOtherScriptLoadStarted.Task.Bounded();

        sut.ResetScripts();
        releaseFirstOtherScriptLoad.SetResult();

        _ = await loadOtherScriptTask;
        _ = await sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);

        // then
        await server
            .Received(2)
            .ScriptLoadAsync(
                Arg.Is<string>(source => source.Contains("return 1", StringComparison.Ordinal)),
                Arg.Any<CommandFlags>()
            );
        await server
            .Received(2)
            .ScriptLoadAsync(
                Arg.Is<string>(source => source.Contains("return 2", StringComparison.Ordinal)),
                Arg.Any<CommandFlags>()
            );
    }

    [Fact]
    public async Task should_not_lose_reset_when_reset_happens_while_reloading_after_previous_reset()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        var secondScriptLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondScriptLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scriptLoadCount = 0;

        server
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);

                if (
                    source.Contains("return 1", StringComparison.Ordinal)
                    && Interlocked.Increment(ref scriptLoadCount) == 2
                )
                {
                    secondScriptLoadStarted.SetResult();

                    return releaseSecondScriptLoad.Task.ContinueWith(
                        _ => _CreateScriptHash(source),
                        AbortToken,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

                return Task.FromResult(_CreateScriptHash(source));
            });

        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        using var sut = new HeadlessRedisScriptsLoader(multiplexer);
        _ = await sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);
        sut.ResetScripts();

        // when
        var reloadTask = sut.EvaluateAsync(db, script, parameters: null, cancellationToken: AbortToken);
        await secondScriptLoadStarted.Task.Bounded();

        sut.ResetScripts();
        releaseSecondScriptLoad.SetResult();

        _ = await reloadTask;

        // then
        await server
            .Received(3)
            .ScriptLoadAsync(
                Arg.Is<string>(source => source.Contains("return 1", StringComparison.Ordinal)),
                Arg.Any<CommandFlags>()
            );
    }

    [Fact]
    public async Task should_reject_multiple_script_definition_instances_for_same_concrete_type()
    {
        // given
        var script = new VariantScriptDefinition("return 1");
        var sameTypeOtherScript = new VariantScriptDefinition("return 2");
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when
        var act = () => sut.LoadAsync([script, sameTypeOtherScript], cancellationToken: AbortToken).AsTask();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*multiple instances*");
        await server.DidNotReceive().ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_not_leave_connection_restored_handler_attached_when_disposed_during_or_before_load()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var attachedHandlers = 0;

        multiplexer
            .When(m => m.ConnectionRestored += Arg.Any<EventHandler<ConnectionFailedEventArgs>>())
            .Do(_ => Interlocked.Increment(ref attachedHandlers));
        multiplexer
            .When(m => m.ConnectionRestored -= Arg.Any<EventHandler<ConnectionFailedEventArgs>>())
            .Do(_ => Interlocked.Decrement(ref attachedHandlers));

        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        server
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);
                loadStarted.TrySetResult();

                return releaseLoad.Task.ContinueWith(
                    _ => _CreateScriptHash(source),
                    AbortToken,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            });

        var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when - dispose while the initial load is still in flight
        var loadTask = sut.LoadAsync([script], cancellationToken: AbortToken).AsTask();
        await loadStarted.Task.Bounded();

        sut.Dispose();
        releaseLoad.SetResult();
        await loadTask;

        // then
        Volatile.Read(ref attachedHandlers).Should().Be(0);

        // and - a loader disposed before any load never attaches a handler
        var preDisposed = new HeadlessRedisScriptsLoader(multiplexer);
        preDisposed.Dispose();
        await preDisposed.LoadAsync([script], cancellationToken: AbortToken);

        Volatile.Read(ref attachedHandlers).Should().Be(0);
    }

    [Fact]
    public async Task should_reload_scripts_when_connection_restores_during_initial_load()
    {
        // given
        var script = CustomReturnOneScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadCount = 0;

        server
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);

                if (Interlocked.Increment(ref loadCount) == 1)
                {
                    loadStarted.SetResult();

                    return releaseFirstLoad.Task.ContinueWith(
                        _ => _CreateScriptHash(source),
                        AbortToken,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

                return Task.FromResult(_CreateScriptHash(source));
            });

        using var sut = new HeadlessRedisScriptsLoader(multiplexer);

        // when - ConnectionRestored fires before the initial SCRIPT LOAD completes
        var loadTask = sut.LoadAsync([script], cancellationToken: AbortToken).AsTask();
        await loadStarted.Task.Bounded();

        var restoredArgs = (ConnectionFailedEventArgs)
            RuntimeHelpers.GetUninitializedObject(typeof(ConnectionFailedEventArgs));
        multiplexer.ConnectionRestored += Raise.EventWith(multiplexer, restoredArgs);
        releaseFirstLoad.SetResult();
        await loadTask;

        // then - the in-flight publish is invalidated and retried
        Volatile.Read(ref loadCount).Should().Be(2);

        // and - on-demand EvaluateAsync also retries when ConnectionRestored fires mid-load
        var onDemandStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOnDemand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onDemandLoads = 0;
        var (multiplexer2, server2) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db2 = Substitute.For<IDatabase>();
        db2.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        server2
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);

                if (Interlocked.Increment(ref onDemandLoads) == 1)
                {
                    onDemandStarted.SetResult();

                    return releaseOnDemand.Task.ContinueWith(
                        _ => _CreateScriptHash(source),
                        AbortToken,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

                return Task.FromResult(_CreateScriptHash(source));
            });

        using var sut2 = new HeadlessRedisScriptsLoader(multiplexer2);
        var evalTask = sut2.EvaluateAsync(db2, script, parameters: null, cancellationToken: AbortToken);
        await onDemandStarted.Task.Bounded();

        multiplexer2.ConnectionRestored += Raise.EventWith(multiplexer2, restoredArgs);
        releaseOnDemand.SetResult();
        _ = await evalTask;

        Volatile.Read(ref onDemandLoads).Should().Be(2);
    }

    [Fact]
    public async Task should_not_cancel_script_load_when_app_time_provider_advances_past_timeout()
    {
        // given
        var fakeTime = new FakeTimeProvider();
        var script = CustomReturnOneScriptDefinition.Instance;
        var otherScript = CustomReturnTwoScriptDefinition.Instance;
        var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
        var db = Substitute.For<IDatabase>();
        db.ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(1)));

        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        server
            .ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                var source = callInfo.ArgAt<string>(0);
                loadStarted.TrySetResult();

                return releaseLoad.Task.ContinueWith(
                    _ => _CreateScriptHash(source),
                    AbortToken,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            });

        using var sut = new HeadlessRedisScriptsLoader(multiplexer, fakeTime);

        // when - LoadAsync in-flight while the injected app clock jumps past 30s
        var loadTask = sut.LoadAsync([script], cancellationToken: AbortToken).AsTask();
        await loadStarted.Task.Bounded();
        fakeTime.Advance(TimeSpan.FromMinutes(1));
        releaseLoad.SetResult();
        await loadTask;

        // and - on-demand EvaluateAsync load while the injected app clock jumps past 30s
        loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var evalTask = sut.EvaluateAsync(db, otherScript, parameters: null, cancellationToken: AbortToken);
        await loadStarted.Task.Bounded();
        fakeTime.Advance(TimeSpan.FromMinutes(1));
        releaseLoad.SetResult();

        var result = await evalTask;

        // then
        ((int)result).Should().Be(1);
    }

    [Fact]
    public async Task should_observe_faults_on_abandoned_script_load_tasks_when_canceled()
    {
        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pending = new TaskCompletionSource<byte[]>();
            var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
            server.ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>()).Returns(_ => pending.Task);

            using var sut = new HeadlessRedisScriptsLoader(multiplexer);
            using var cts = new CancellationTokenSource();

            var loadTask = sut.LoadAsync([CustomReturnOneScriptDefinition.Instance], cts.Token).AsTask();
            await cts.CancelAsync();

            try
            {
                await loadTask;
            }
            catch (OperationCanceledException) { }

            pending.SetException(abandoned);
            pending = null!;
        });

        await _AssertFaultIsObservedAsync(async abandoned =>
        {
            var pending = new TaskCompletionSource<byte[]>();
            var (multiplexer, server) = _CreateMultiplexerWithServer(isConnected: true, isReplica: false);
            var db = Substitute.For<IDatabase>();
            server.ScriptLoadAsync(Arg.Any<string>(), Arg.Any<CommandFlags>()).Returns(_ => pending.Task);

            using var sut = new HeadlessRedisScriptsLoader(multiplexer);
            using var cts = new CancellationTokenSource();

            var evalTask = sut.EvaluateAsync(db, CustomReturnOneScriptDefinition.Instance, parameters: null, cts.Token);
            await cts.CancelAsync();

            try
            {
                await evalTask;
            }
            catch (OperationCanceledException) { }

            pending.SetException(abandoned);
            pending = null!;
        });
    }

    private static async Task _AssertFaultIsObservedAsync(Func<Exception, Task> abandonTask)
    {
        var abandoned = new InvalidOperationException("abandoned");
        var control = new InvalidOperationException("control");
        var unobserved = new ConcurrentQueue<Exception>();

        void collect(object? _, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.InnerExceptions)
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

    private static (IConnectionMultiplexer Multiplexer, IServer Server) _CreateMultiplexerWithServer(
        bool isConnected,
        bool isReplica
    )
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var server = Substitute.For<IServer>();
        var endpoint = new IPEndPoint(IPAddress.Loopback, 6379);

        multiplexer.GetEndPoints().Returns([endpoint]);
        multiplexer.GetServer(endpoint).Returns(server);
        server.IsConnected.Returns(isConnected);
        server.IsReplica.Returns(isReplica);

        return (multiplexer, server);
    }

    private static IServer _CreateServer(bool isConnected, bool isReplica)
    {
        var server = Substitute.For<IServer>();

        server.IsConnected.Returns(isConnected);
        server.IsReplica.Returns(isReplica);

        return server;
    }

    private static void _AssertNoWritableEndpointMetadata(RedisConnectionException exception)
    {
        exception.FailureType.Should().Be(ConnectionFailureType.UnableToConnect);
#pragma warning disable SER007 // Flags is still experimental; the test must assert the CommandRetryNever flag the loader sets.
        exception.Flags.Should().Be(CommandFlags.CommandRetryNever);
#pragma warning restore SER007
        exception.CommandStatus.Should().Be(CommandStatus.Unknown);
    }

    private static byte[] _CreateScriptHash(string source)
    {
#pragma warning disable CA5350 // Redis keys cached scripts by the SHA1 of their source; this digest has no security role.
        return SHA1.HashData(Encoding.UTF8.GetBytes(source));
#pragma warning restore CA5350
    }

    private sealed class CustomReturnOneScriptDefinition : RedisScriptDefinition
    {
        public static CustomReturnOneScriptDefinition Instance { get; } = new();

        private CustomReturnOneScriptDefinition()
            : base("return 1") { }
    }

    private sealed class CustomReturnTwoScriptDefinition : RedisScriptDefinition
    {
        public static CustomReturnTwoScriptDefinition Instance { get; } = new();

        private CustomReturnTwoScriptDefinition()
            : base("return 2") { }
    }

    private sealed class CustomReturnThreeScriptDefinition : RedisScriptDefinition
    {
        public static CustomReturnThreeScriptDefinition Instance { get; } = new();

        private CustomReturnThreeScriptDefinition()
            : base("return 3") { }
    }

    private sealed class CustomReturnFourScriptDefinition : RedisScriptDefinition
    {
        public static CustomReturnFourScriptDefinition Instance { get; } = new();

        private CustomReturnFourScriptDefinition()
            : base("return 4") { }
    }

    private sealed class VariantScriptDefinition(string source) : RedisScriptDefinition(source);
}
