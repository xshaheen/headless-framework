// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;

namespace Tests.Shutdown;

/// <summary>
/// A test host that fakes the app clock and stops advancing it must still be disposed, whatever a publish is doing at
/// that moment. Disposing a host without stopping it never raises <c>ApplicationStopping</c>.
/// </summary>
/// <remarks>
/// Each test disposes its provider last instead of through <c>await using</c>, so a shutdown that never ends fails the
/// test's own bounded wait rather than hanging the run in cleanup.
/// </remarks>
public sealed class FrozenClockShutdownTests : TestBase
{
    private const string _MessageName = "orders.placed";
    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(17);
    private static readonly TimeSpan _ShutdownTimeout = TimeSpan.FromSeconds(23);

    private readonly TimerSignalingFakeTimeProvider _appClock = new(DateTimeOffset.UnixEpoch);
    private readonly TimerSignalingFakeTimeProvider _backoffClock = new(DateTimeOffset.UnixEpoch);
    private readonly StubBusTransport _transport = new();
    private readonly RecordingLoggerProvider _logs = new(minLevel: LogLevel.Error);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_end_a_publish_waiting_for_its_next_in_process_retry_when_the_host_is_disposed(
        bool parallelSend
    )
    {
        // given: a publish that keeps failing waits for its next in-process retry, on a clock nobody advances
        _transport.Send = static _ => Task.FromResult(OperateResult.Failed(new IOException("broker down")));
        var provider = await _StartHostAsync(parallelSend);
        var retryArmed = _appClock.WatchForTimer(_RetryDelay);
        var stored = await _StoreAsync(provider);
        var publishing = provider.GetRequiredService<IDispatcher>().EnqueueToPublish(stored, AbortToken).AsTask();
        await retryArmed.Bounded();

        // when: neither clock moves again, so only the retry's own cancellation can end the wait
        await provider.GetRequiredService<IBootstrapper>().DisposeAsync().Bounded();
        await publishing.Bounded();

        // then: the cut-off burst ended without another attempt, and left the row for persisted retry
        _transport.Attempts.Should().Be(1);
        var row = await provider
            .GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetPublishedMessageAsync(stored.StorageId, AbortToken);
        row!.StatusName.Should().Be(StatusName.Scheduled);

        // and: stopping it is not reported as a failure
        _logs.Entries.Should().BeEmpty();
        await provider.DisposeAsync().Bounded();
    }

    [Fact]
    public async Task should_bound_disposal_by_the_backoff_clock_when_the_app_clock_is_frozen()
    {
        // given: a publish the transport never finishes, whatever its token says
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transport.Send = async _ =>
        {
            sending.TrySetResult();
            await release.Task;
            return OperateResult.Success;
        };
        var provider = await _StartHostAsync(parallelSend: true);
        var stored = await _StoreAsync(provider);
        await provider.GetRequiredService<IDispatcher>().EnqueueToPublish(stored, AbortToken);
        await sending.Task.Bounded();

        // when: only the back-off clock moves
        var budgetArmed = _backoffClock.WatchForTimer(_ShutdownTimeout);
        var disposing = provider.GetRequiredService<IBootstrapper>().DisposeAsync().AsTask();
        await budgetArmed.Bounded();
        var completedInsideTheBudget = disposing.IsCompleted;
        _backoffClock.Advance(_ShutdownTimeout);

        // then
        try
        {
            await disposing.Bounded();
        }
        finally
        {
            release.TrySetResult();
        }

        completedInsideTheBudget.Should().BeFalse("the publish still runs inside the shutdown budget");
        await provider.DisposeAsync().Bounded();
    }

    private async Task<ServiceProvider> _StartHostAsync(bool parallelSend)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton<TimeProvider>(_appClock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, _backoffClock);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.Options.EnablePublishParallelSend = parallelSend;
            setup.Options.ShutdownTimeout = _ShutdownTimeout;
            var retry = setup.Options.RetryPolicy.RetryStrategy;
            retry.Delay = _RetryDelay;
            retry.BackoffType = DelayBackoffType.Constant;
            retry.UseJitter = false;
        });
        services.AddSingleton<IBusTransport>(_transport);

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private async Task<MediumMessage> _StoreAsync(IServiceProvider provider)
    {
        var id = Guid.CreateVersion7().ToString();
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = _MessageName,
            },
            new { Id = id }
        );
        return await provider
            .GetRequiredService<IDataStorage>()
            .StoreMessageAsync(_MessageName, message, cancellationToken: AbortToken);
    }

    private sealed class StubBusTransport : IBusTransport
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public Func<CancellationToken, Task<OperateResult>> Send { get; set; } =
            static _ => Task.FromResult(OperateResult.Success);

        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            return Send(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
