// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Channels;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Guarantees;

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
namespace Tests.CircuitBreaker;

public sealed class CircuitBreakerStateManagerTests : TestBase
{
    private const string _Group = "test.group";
    private static readonly DateTimeOffset _FixedStart = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);
    private readonly List<IMeterFactory> _meterFactories = [];

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TaskCompletionSource _Tcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CircuitBreakerStateManager _Create(
        int failureThreshold = 5,
        TimeSpan? openDuration = null,
        TimeSpan? maxOpenDuration = null,
        int successfulCyclesToResetEscalation = 3,
        TimeProvider? timeProvider = null,
        ICircuitStateObserver? observer = null
    )
    {
        var opts = new CircuitBreakerOptions
        {
            FailureThreshold = failureThreshold,
            OpenDuration = openDuration ?? TimeSpan.FromSeconds(30),
            MaxOpenDuration = maxOpenDuration ?? TimeSpan.FromSeconds(240),
            SuccessfulCyclesToResetEscalation = successfulCyclesToResetEscalation,
        };

        // Owned by the test: disposed in DisposeAsyncCore so the meter stays alive for the test.
        var meterFactory = CircuitBreakerTestHelpers.CreateMeterFactory();
        _meterFactories.Add(meterFactory);
        return new CircuitBreakerStateManager(
            Options.Create(opts),
            new ConsumerCircuitBreakerRegistry(),
            new NullLogger<CircuitBreakerStateManager>(),
            new CircuitBreakerMetrics(meterFactory),
            timeProvider ?? new FakeTimeProvider(),
            observer is null ? null : new CircuitStateObservers(new ObserverServices(observer))
        );
    }

    private CircuitBreakerHarness _CreateHarness(
        int failureThreshold = 5,
        TimeSpan? openDuration = null,
        TimeSpan? maxOpenDuration = null,
        int successfulCyclesToResetEscalation = 3,
        string group = _Group,
        bool registerCallbacks = true,
        DateTimeOffset? startTime = null,
        ICircuitStateObserver? observer = null,
        Func<long, ValueTask>? onResume = null
    )
    {
        var timeProvider = startTime.HasValue ? new FakeTimeProvider(startTime.Value) : new FakeTimeProvider();
        var manager = _Create(
            failureThreshold: failureThreshold,
            openDuration: openDuration,
            maxOpenDuration: maxOpenDuration,
            successfulCyclesToResetEscalation: successfulCyclesToResetEscalation,
            timeProvider: timeProvider,
            observer: observer
        );
        try
        {
            return new CircuitBreakerHarness(manager, timeProvider, group, registerCallbacks, onResume);
        }
        catch
        {
            manager.Dispose();
            throw;
        }
    }

    private static async Task _ReportTransientFailuresAsync(ICircuitBreakerStateManager sut, string group, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await sut.ReportFailureAsync(group, 0, new TimeoutException("transient"), AbortToken).ConfigureAwait(false);
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var meterFactory in _meterFactories)
        {
            meterFactory.Dispose();
        }

        _meterFactories.Clear();
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    private sealed class CircuitBreakerHarness : IAsyncDisposable, IDisposable
    {
        private readonly string _group;
        private readonly Func<long, ValueTask>? _onResume;
        private readonly Channel<long> _pauses = Channel.CreateUnbounded<long>();
        private readonly Channel<long> _resumes = Channel.CreateUnbounded<long>();
        private int _pauseCount;
        private int _resumeCount;
        private long _lastPauseEpoch;
        private long _lastResumeEpoch;

        public CircuitBreakerHarness(
            CircuitBreakerStateManager manager,
            FakeTimeProvider timeProvider,
            string group = _Group,
            bool registerCallbacks = true,
            Func<long, ValueTask>? onResume = null
        )
        {
            Manager = manager;
            TimeProvider = timeProvider;
            _group = group;
            _onResume = onResume;
            if (registerCallbacks)
            {
                RegisterCallbacks(group);
            }
        }

        public CircuitBreakerStateManager Manager { get; }
        public FakeTimeProvider TimeProvider { get; }
        public int PauseCount => Volatile.Read(ref _pauseCount);
        public int ResumeCount => Volatile.Read(ref _resumeCount);
        public long LastPauseEpoch => Volatile.Read(ref _lastPauseEpoch);
        public long LastResumeEpoch => Volatile.Read(ref _lastResumeEpoch);

        public void RegisterCallbacks(string? group = null)
        {
            Manager.RegisterConsumerCallbacks(
                group ?? _group,
                onPause: _OnPause,
                onResume: _onResume is null ? _OnResumeSync : _OnResumeAsync
            );
        }

        public long AcquireProbe() => Manager.TryAcquireHalfOpenProbe(_group)!.Value;

        public Task TripAsync(int failures = 1) => _ReportTransientFailuresAsync(Manager, _group, failures);

        public Task<long> WaitForPauseAsync() =>
            _pauses.Reader.ReadAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        public Task<long> WaitForResumeAsync() =>
            _resumes.Reader.ReadAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        public async Task AdvanceToHalfOpenAsync(TimeSpan duration)
        {
            TimeProvider.Advance(duration);
            await WaitForResumeAsync().ConfigureAwait(false);
        }

        public async Task TripToHalfOpenAsync(TimeSpan openDuration, int failures = 1)
        {
            await TripAsync(failures).ConfigureAwait(false);
            await AdvanceToHalfOpenAsync(openDuration).ConfigureAwait(false);
        }

        public async Task CompleteHealthyCycleAsync(TimeSpan openDuration)
        {
            await TripToHalfOpenAsync(openDuration).ConfigureAwait(false);
            await Manager.ReportSuccessAsync(_group, AcquireProbe(), AbortToken).ConfigureAwait(false);
        }

        public async Task<CircuitRetryDecision> OpenAndAcquireProbeWithPendingSiblingAsync(
            MessageLane lane,
            string consumerGroup,
            TimeSpan openDuration
        )
        {
            await TripAsync().ConfigureAwait(false);
            TimeProvider.Advance(openDuration);

            var retryProbe = Manager.GetRetryDecision(lane, consumerGroup);
            var sibling = Manager.GetRetryDecision(lane, consumerGroup);

            retryProbe.Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);
            sibling.Kind.Should().Be(CircuitRetryDecisionKind.ProbePending);
            sibling.ProbeOutcome!.IsCompleted.Should().BeFalse();
            return sibling;
        }

        public async Task<(long StaleEpoch, long ProbeEpoch)> AdmitThenTripToHalfOpenProbeAsync()
        {
            var staleEpoch = Manager.TryAcquireHalfOpenProbe(_group)!.Value;
            await Manager
                .ReportFailureAsync(_group, staleEpoch, new TimeoutException(), AbortToken)
                .ConfigureAwait(false);
            await AdvanceToHalfOpenAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var probeEpoch = AcquireProbe();
            probeEpoch.Should().NotBe(staleEpoch);
            return (staleEpoch, probeEpoch);
        }

        public void Dispose() => Manager.Dispose();

        public ValueTask DisposeAsync() => Manager.DisposeAsync();

        private ValueTask _OnPause(long epoch)
        {
            Interlocked.Increment(ref _pauseCount);
            Volatile.Write(ref _lastPauseEpoch, epoch);
            _pauses.Writer.TryWrite(epoch);
            return ValueTask.CompletedTask;
        }

        private ValueTask _OnResumeSync(long epoch)
        {
            _RecordResume(epoch);
            return ValueTask.CompletedTask;
        }

        private async ValueTask _OnResumeAsync(long epoch)
        {
            _RecordResume(epoch);
            await _onResume!(epoch).ConfigureAwait(false);
        }

        private void _RecordResume(long epoch)
        {
            Interlocked.Increment(ref _resumeCount);
            Volatile.Write(ref _lastResumeEpoch, epoch);
            _resumes.Writer.TryWrite(epoch);
        }
    }

    private sealed class RecordingCircuitObserver : ICircuitStateObserver
    {
        private readonly Lock _lock = new();
        private readonly List<string> _changes = [];

        public IReadOnlyList<string> Changes
        {
            get
            {
                lock (_lock)
                {
                    return [.. _changes];
                }
            }
        }

        public void OnCircuitChanged(string circuitKey)
        {
            lock (_lock)
            {
                _changes.Add(circuitKey);
            }
        }
    }

    private sealed class ObserverServices(ICircuitStateObserver observer) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEnumerable<ICircuitStateObserver>) ? new[] { observer } : null;
    }

    private sealed class DelegateCircuitObserver(Action<string> onChanged) : ICircuitStateObserver
    {
        public void OnCircuitChanged(string circuitKey) => onChanged(circuitKey);
    }

    // -------------------------------------------------------------------------
    // Observer & Container Lifecycle Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_tell_observers_each_counted_failure_and_the_trip_when_failures_are_transient()
    {
        var observer = new RecordingCircuitObserver();
        await using var h = _CreateHarness(failureThreshold: 2, registerCallbacks: false, observer: observer);

        await h.Manager.ReportFailureAsync(_Group, 0, new ArgumentException("bad arg"), AbortToken);
        await h.TripAsync(2);

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        observer.Changes.Should().Equal(_Group, _Group);
    }

    [Fact]
    public async Task should_tell_observers_each_transition_when_a_circuit_opens_half_opens_and_closes()
    {
        var observer = new RecordingCircuitObserver();
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromSeconds(30),
            registerCallbacks: false,
            observer: observer
        );
        await h.TripAsync();

        h.TimeProvider.Advance(TimeSpan.FromSeconds(30));

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);
        observer.Changes.Should().HaveCount(2);

        await h.Manager.ReportSuccessAsync(_Group, h.AcquireProbe(), AbortToken);
        await h.Manager.ForceOpenAsync(_Group, AbortToken);
        await h.Manager.ResetAsync(_Group, AbortToken);

        (await h.Manager.ResetAsync(_Group, AbortToken)).Should().BeFalse();
        observer.Changes.Should().HaveCount(5).And.OnlyContain(key => key == _Group);
    }

    [Fact]
    public async Task should_tell_observers_when_a_success_clears_the_failure_count_or_the_circuit_is_removed()
    {
        var observer = new RecordingCircuitObserver();
        await using var h = _CreateHarness(failureThreshold: 5, registerCallbacks: false, observer: observer);
        await h.TripAsync();

        await h.Manager.ReportSuccessAsync(_Group, 0, AbortToken);
        await h.Manager.ReportSuccessAsync(_Group, 0, AbortToken);
        observer.Changes.Should().HaveCount(2);

        await h.Manager.RemoveConsumerAsync(_Group);

        h.Manager.GetSnapshot(_Group).Should().BeNull();
        observer.Changes.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_remove_a_circuit_without_failing_when_the_container_is_disposed_before_its_first_change()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        await services.DisposeAsync();
        var meterFactory = CircuitBreakerTestHelpers.CreateMeterFactory();
        _meterFactories.Add(meterFactory);
        await using var sut = new CircuitBreakerStateManager(
            Options.Create(new CircuitBreakerOptions()),
            new ConsumerCircuitBreakerRegistry(),
            new NullLogger<CircuitBreakerStateManager>(),
            new CircuitBreakerMetrics(meterFactory),
            new FakeTimeProvider(),
            new CircuitStateObservers(services)
        );
        sut.RegisterKnownConsumers([_Group]);

        var remove = async () => await sut.RemoveConsumerAsync(_Group);

        await remove.Should().NotThrowAsync();
        sut.GetSnapshot(_Group).Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // Threshold & Closed-State Tests
    // -------------------------------------------------------------------------

    [Theory]
    [Guarantee("MSG-CB-01")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task should_open_only_after_reaching_failure_threshold(int failureThreshold)
    {
        await using var h = _CreateHarness(failureThreshold: failureThreshold);

        if (failureThreshold > 1)
        {
            await h.TripAsync(failureThreshold - 1);
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
            h.Manager.IsOpen(_Group).Should().BeFalse();
            h.PauseCount.Should().Be(0);
        }

        await h.TripAsync();

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.Manager.IsOpen(_Group).Should().BeTrue();
        h.PauseCount.Should().Be(1);
    }

    [Fact]
    public async Task should_not_trip_on_non_transient_exception()
    {
        await using var sut = _Create(failureThreshold: 1);

        await sut.ReportFailureAsync(_Group, 0, new ArgumentException("bad arg"), AbortToken);

        sut.IsOpen(_Group).Should().BeFalse();
    }

    [Fact]
    public async Task should_reset_counter_on_success()
    {
        await using var sut = _Create(failureThreshold: 5);

        await _ReportTransientFailuresAsync(sut, _Group, 4);
        await sut.ReportSuccessAsync(_Group, 0, AbortToken);
        await _ReportTransientFailuresAsync(sut, _Group, 4);

        sut.IsOpen(_Group).Should().BeFalse();
    }

    // -------------------------------------------------------------------------
    // HalfOpen & Probe Tests
    // -------------------------------------------------------------------------

    [Fact]
    [Guarantee("MSG-CB-01")]
    public async Task should_transition_from_open_to_halfopen_after_timer()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));

        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));

        h.Manager.IsOpen(_Group).Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);
        h.ResumeCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false, CircuitBreakerState.HalfOpen)]
    [InlineData(true, CircuitBreakerState.Open)]
    public async Task pre_handler_failure_in_halfopen_handles_transient_and_non_transient_errors(
        bool isTransient,
        CircuitBreakerState expectedState
    )
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));
        Exception failure = isTransient ? new TimeoutException("store") : new InvalidOperationException("store");

        await h.Manager.ReportPreHandlerFailureAsync(_Group, failure, h.AcquireProbe(), AbortToken);

        h.Manager.GetState(_Group).Should().Be(expectedState);
        if (!isTransient)
        {
            h.Manager.TryAcquireHalfOpenProbe(_Group).Should().NotBeNull();
        }
    }

    [Fact]
    [Guarantee("MSG-CB-01")]
    public async Task should_allow_only_one_halfopen_probe_at_a_time()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));

        h.Manager.TryAcquireHalfOpenProbe(_Group).Should().NotBeNull();
        h.Manager.TryAcquireHalfOpenProbe(_Group).Should().BeNull();
    }

    [Fact]
    public async Task retry_decision_uses_authoritative_next_probe_boundary()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));
        var beforeOpen = h.TimeProvider.GetUtcNow();
        await h.TripAsync();

        var decision = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);
        decision.Kind.Should().Be(CircuitRetryDecisionKind.Closed, "the lane-qualified group is independent");

        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        h.RegisterCallbacks(laneGroup);
        await h.Manager.ReportFailureAsync(laneGroup, 0, new TimeoutException(), AbortToken);

        decision = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);
        decision.Kind.Should().Be(CircuitRetryDecisionKind.Defer);
        decision.NextProbeAt.Should().BeAfter(beforeOpen);
        decision.NextProbeAt.Should().BeOnOrBefore(beforeOpen.AddMinutes(1));
    }

    [Fact]
    public async Task overdue_open_retry_claim_advances_generation_before_timer_callback()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            startTime: _FixedStart
        );
        await h.TripAsync();
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));

        var decision = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);

        decision.Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.HalfOpen);
        await h.WaitForResumeAsync();
    }

    [Fact]
    public async Task retry_and_transport_share_one_halfopen_probe_generation_and_outcome()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(30),
            group: laneGroup
        );
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));

        var retryProbe = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);
        var sibling = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);

        retryProbe.Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);
        sibling.Kind.Should().Be(CircuitRetryDecisionKind.ProbePending);
        h.Manager.TryAcquireHalfOpenProbe(laneGroup).Should().BeNull("transport shares the same probe slot");

        await h.Manager.ReportSuccessAsync(laneGroup, retryProbe.Epoch, AbortToken);
        var outcome = await sibling.ProbeOutcome!.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        outcome.Kind.Should().Be(CircuitRetryProbeOutcomeKind.Closed);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task halfopen_reopen_resolves_pending_sibling_at_expected_boundary(
        bool isFailure,
        int expectedOpenMinutes
    )
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            startTime: _FixedStart
        );
        var sibling = await h.OpenAndAcquireProbeWithPendingSiblingAsync(
            MessageLane.Bus,
            _Group,
            TimeSpan.FromMinutes(1)
        );

        // Move the clock past the original open instant so the boundary must derive from the reopen instant.
        h.TimeProvider.Advance(TimeSpan.FromSeconds(10));
        var reopenedAt = h.TimeProvider.GetUtcNow();

        if (isFailure)
        {
            await h.Manager.ReportFailureAsync(laneGroup, sibling.Epoch, new TimeoutException(), AbortToken);
        }
        else
        {
            await h.Manager.AbortHalfOpenProbeAsync(laneGroup);
        }

        var outcome = await sibling.ProbeOutcome!.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        outcome.Kind.Should().Be(CircuitRetryProbeOutcomeKind.Reopened);
        outcome.NextProbeAt.Should().Be(reopenedAt.Add(TimeSpan.FromMinutes(expectedOpenMinutes)));
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.Open);
        h.Manager.GetRetryDecision(MessageLane.Bus, _Group).NextProbeAt.Should().Be(outcome.NextProbeAt);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("dispose")]
    [InlineData("remove")]
    public async Task terminating_probe_resolves_pending_sibling_as_uncertain(string action)
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            startTime: _FixedStart
        );
        var sibling = await h.OpenAndAcquireProbeWithPendingSiblingAsync(
            MessageLane.Bus,
            _Group,
            TimeSpan.FromMinutes(1)
        );

        switch (action)
        {
            case "release":
                h.Manager.ReleaseHalfOpenProbe(laneGroup, sibling.Epoch);
                break;
            case "dispose":
                await h.DisposeAsync();
                break;
            case "remove":
                await h.Manager.RemoveConsumerAsync(laneGroup);
                break;
        }

        var outcome = await sibling.ProbeOutcome!.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        outcome.Kind.Should().Be(CircuitRetryProbeOutcomeKind.Uncertain);
        outcome.NextProbeAt.Should().BeNull();
        if (string.Equals(action, "release", StringComparison.Ordinal))
        {
            h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.HalfOpen, "release does not change state");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task stale_release_does_not_clear_newer_halfopen_probe(bool fromHalfOpen)
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup
        );

        long staleEpoch;
        if (fromHalfOpen)
        {
            await h.TripAsync();
            h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
            var abandonedProbe = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);
            abandonedProbe.Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);
            staleEpoch = abandonedProbe.Epoch;
        }
        else
        {
            var closedEpoch = h.Manager.TryAcquireHalfOpenProbe(laneGroup);
            closedEpoch.Should().NotBeNull();
            staleEpoch = closedEpoch!.Value;
        }

        await h.Manager.ForceOpenAsync(laneGroup, AbortToken);
        h.TimeProvider.Advance(TimeSpan.FromMinutes(fromHalfOpen ? 2 : 1));
        h.Manager.GetRetryDecision(MessageLane.Bus, _Group).Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);

        h.Manager.ReleaseHalfOpenProbe(laneGroup, staleEpoch);

        h.Manager.TryAcquireHalfOpenProbe(laneGroup).Should().BeNull();
        h.Manager.GetRetryDecision(MessageLane.Bus, _Group).ProbeOutcome!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task holds_half_open_probe_returns_true_only_for_active_half_open_probe_epoch()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup
        );

        // Closed state: false even for non-zero epochs
        h.Manager.HoldsHalfOpenProbe(laneGroup, 0).Should().BeFalse();
        h.Manager.HoldsHalfOpenProbe(laneGroup, 1).Should().BeFalse();

        // HalfOpen without probe acquired: false
        await h.TripAsync();
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.HalfOpen);
        h.Manager.HoldsHalfOpenProbe(laneGroup, 1).Should().BeFalse();
        h.Manager.HoldsHalfOpenProbe(laneGroup, 2).Should().BeFalse();

        // HalfOpen with probe acquired: true only for the acquired epoch
        var probeEpoch = h.Manager.TryAcquireHalfOpenProbe(laneGroup)!.Value;
        h.Manager.HoldsHalfOpenProbe(laneGroup, probeEpoch).Should().BeTrue();
        h.Manager.HoldsHalfOpenProbe(laneGroup, 0).Should().BeFalse();
        h.Manager.HoldsHalfOpenProbe(laneGroup, probeEpoch - 1).Should().BeFalse();
        h.Manager.HoldsHalfOpenProbe(laneGroup, probeEpoch + 1).Should().BeFalse();

        // After probe release: false
        h.Manager.ReleaseHalfOpenProbe(laneGroup, probeEpoch);
        h.Manager.HoldsHalfOpenProbe(laneGroup, probeEpoch).Should().BeFalse();
    }

    [Theory]
    [Guarantee("MSG-CB-01")]
    [InlineData("success")]
    [InlineData("transient")]
    [InlineData("non-transient")]
    public async Task halfopen_probe_outcome_transitions_as_expected(string outcome)
    {
        var threshold = string.Equals(outcome, "non-transient", StringComparison.Ordinal) ? 2 : 1;
        await using var h = _CreateHarness(failureThreshold: threshold, openDuration: TimeSpan.FromMilliseconds(30));
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30), failures: threshold);

        switch (outcome)
        {
            case "success":
                await h.Manager.ReportSuccessAsync(_Group, h.AcquireProbe(), AbortToken);
                h.Manager.IsOpen(_Group).Should().BeFalse();
                break;
            case "transient":
                await h.Manager.ReportFailureAsync(
                    _Group,
                    h.AcquireProbe(),
                    new BrokerConnectionException(new InvalidOperationException("broker down")),
                    AbortToken
                );
                h.Manager.IsOpen(_Group).Should().BeTrue();
                h.PauseCount.Should().Be(2);
                break;
            default:
                await h.Manager.ReportFailureAsync(
                    _Group,
                    h.AcquireProbe(),
                    new ArgumentException("bad message payload"),
                    AbortToken
                );
                h.Manager.IsOpen(_Group).Should().BeFalse();
                // The old failure streak must not survive the close.
                await h.TripAsync();
                h.Manager.IsOpen(_Group).Should().BeFalse();
                break;
        }
    }

    [Theory]
    [Guarantee("MSG-CB-02")]
    [InlineData("transient")]
    [InlineData("non-transient")]
    [InlineData("success")]
    public async Task should_ignore_stale_report_when_halfopen(string reportKind)
    {
        await using var h = _CreateHarness(failureThreshold: 1);
        var (staleEpoch, probeEpoch) = await h.AdmitThenTripToHalfOpenProbeAsync();
        var escalationBefore = h.Manager.GetSnapshot(_Group)!.EscalationLevel;

        switch (reportKind)
        {
            case "transient":
                await h.Manager.ReportFailureAsync(_Group, staleEpoch, new TimeoutException("late"), AbortToken);
                break;
            case "non-transient":
                await h.Manager.ReportFailureAsync(
                    _Group,
                    staleEpoch,
                    new ArgumentException("bad payload"),
                    AbortToken
                );
                break;
            default:
                await h.Manager.ReportSuccessAsync(_Group, staleEpoch, AbortToken);
                break;
        }

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);
        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().Be(escalationBefore);
        h.Manager.TryAcquireHalfOpenProbe(_Group).Should().BeNull("the probe is still held");

        if (string.Equals(reportKind, "transient", StringComparison.Ordinal))
        {
            await h.Manager.ReportSuccessAsync(_Group, probeEpoch, AbortToken);
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        }
        else if (string.Equals(reportKind, "non-transient", StringComparison.Ordinal))
        {
            await h.Manager.ReportFailureAsync(_Group, probeEpoch, new TimeoutException("still down"), AbortToken);
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        }
    }

    // -------------------------------------------------------------------------
    // Escalation & Timer Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_escalate_open_duration_on_repeated_reopens()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            maxOpenDuration: TimeSpan.FromMilliseconds(200)
        );

        // First open: 20ms (level 0 → 1) → HalfOpen → reopen: 40ms (level 1 → 2) → reopen: 80ms (level 2 → 3)
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(20));
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);
        await h.AdvanceToHalfOpenAsync(TimeSpan.FromMilliseconds(40));
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);

        h.TimeProvider.Advance(TimeSpan.FromMilliseconds(80) - TimeSpan.FromTicks(1));
        h.Manager.IsOpen(_Group).Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);

        await h.AdvanceToHalfOpenAsync(TimeSpan.FromTicks(1));
        h.Manager.IsOpen(_Group).Should().BeTrue(); // HalfOpen counts as open
    }

    [Fact]
    public async Task should_reset_escalation_after_3_healthy_cycles()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            successfulCyclesToResetEscalation: 3
        );

        await h.CompleteHealthyCycleAsync(TimeSpan.FromMilliseconds(20));
        await h.CompleteHealthyCycleAsync(TimeSpan.FromMilliseconds(40));
        await h.CompleteHealthyCycleAsync(TimeSpan.FromMilliseconds(80));

        h.Manager.IsOpen(_Group).Should().BeFalse();
    }

    [Fact]
    public async Task should_require_consecutive_healthy_cycles_to_reset_escalation()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            successfulCyclesToResetEscalation: 3
        );

        await h.CompleteHealthyCycleAsync(TimeSpan.FromMilliseconds(20));
        await h.CompleteHealthyCycleAsync(TimeSpan.FromMilliseconds(40));

        // Break the healthy streak with another outage.
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(80));
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);
        await h.AdvanceToHalfOpenAsync(TimeSpan.FromMilliseconds(160));

        // If the streak was not reset on reopen, this single healthy close would reset escalation.
        await h.Manager.ReportSuccessAsync(_Group, h.AcquireProbe(), AbortToken);
        await h.TripAsync();

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task should_not_reset_escalation_when_repeated_non_transient_close()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            successfulCyclesToResetEscalation: 3
        );

        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(20));
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);
        await h.AdvanceToHalfOpenAsync(TimeSpan.FromMilliseconds(40));

        var escalationBefore = h.Manager.GetSnapshot(_Group)!.EscalationLevel;
        escalationBefore.Should().BePositive();

        for (var i = 0; i < 3; i++)
        {
            await h.Manager.ReportFailureAsync(
                _Group,
                h.AcquireProbe(),
                new ArgumentException("bad payload"),
                AbortToken
            );
            h.Manager.IsOpen(_Group).Should().BeFalse();
            await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(80 * Math.Pow(2, i)));
        }

        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().BeGreaterThanOrEqualTo(escalationBefore);
    }

    [Fact]
    public async Task should_dispose_stale_timer_on_reopen()
    {
        await using var h = _CreateHarness(
            failureThreshold: 2,
            openDuration: TimeSpan.FromMilliseconds(30),
            maxOpenDuration: TimeSpan.FromMilliseconds(500)
        );

        await h.TripAsync(2);
        h.Manager.IsOpen(_Group).Should().BeTrue();

        await h.AdvanceToHalfOpenAsync(TimeSpan.FromMilliseconds(30));
        h.ResumeCount.Should().Be(1);

        // Re-trip from HalfOpen: escalation makes the replacement open 60ms, so 30ms stays Open.
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);
        h.TimeProvider.Advance(TimeSpan.FromMilliseconds(30));
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.ResumeCount.Should().Be(1);

        h.TimeProvider.Advance(TimeSpan.FromMilliseconds(30) - TimeSpan.FromTicks(1));
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        await h.AdvanceToHalfOpenAsync(TimeSpan.FromTicks(1));
        h.ResumeCount.Should().Be(2);
    }

    [Theory]
    [InlineData(-1, CircuitBreakerState.Open, false)]
    [InlineData(0, CircuitBreakerState.HalfOpen, true)]
    public async Task timer_transitions_only_at_exact_open_duration(
        long tickOffset,
        CircuitBreakerState expectedState,
        bool expectResume
    )
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));
        await h.TripAsync();

        h.TimeProvider.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(tickOffset));

        h.Manager.GetState(_Group).Should().Be(expectedState);
        if (expectResume)
        {
            await h.WaitForResumeAsync();
        }
    }

    [Fact]
    public async Task timer_does_not_transition_when_captured_epoch_moves()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));
        await h.TripAsync();

        // Move the state's epoch directly to exercise the timer callback's last defense against a race.
        var groupsValue = typeof(CircuitBreakerStateManager)
            .GetField("_circuits", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .GetValue(h.Manager)!;
        var state = groupsValue.GetType().GetProperty("Item")!.GetValue(groupsValue, [_Group]);
        state!.GetType().GetProperty("CurrentEpoch")!.SetValue(state, 999L);

        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task dispose_prevents_timer_transition_after_open_duration()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));
        await h.TripAsync();
        await h.DisposeAsync();

        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));

        h.ResumeCount.Should().Be(0);
    }

    // -------------------------------------------------------------------------
    // Callback Epoch & In-Flight Resume Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task timer_resume_receives_epoch_newer_than_pause()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(20));

        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));

        h.LastResumeEpoch.Should().BePositive();
        h.LastResumeEpoch.Should().BeGreaterThan(h.LastPauseEpoch);
    }

    [Fact]
    public async Task retry_decision_launches_resume_with_new_epoch()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        var releaseResume = _Tcs();
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            onResume: _ => new ValueTask(releaseResume.Task.Bounded())
        );
        await h.TripAsync();
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));

        var decision = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);

        decision.Kind.Should().Be(CircuitRetryDecisionKind.ProbeAcquired);
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.HalfOpen);
        await h.WaitForResumeAsync();
        h.LastResumeEpoch.Should().BePositive();
        h.LastResumeEpoch.Should().BeGreaterThan(h.LastPauseEpoch);
        releaseResume.TrySetResult();
    }

    [Fact]
    public async Task reset_invokes_resume_with_new_epoch()
    {
        var releaseResume = _Tcs();
        await using var h = _CreateHarness(failureThreshold: 1, onResume: _ => new ValueTask(
            releaseResume.Task.Bounded()
        ));
        await h.TripAsync();

        var resetTask = h.Manager.ResetAsync(_Group, AbortToken).AsTask();
        await h.WaitForResumeAsync();
        releaseResume.TrySetResult();
        var reset = await resetTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        reset.Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        h.LastResumeEpoch.Should().BePositive();
        h.LastResumeEpoch.Should().BeGreaterThan(h.LastPauseEpoch);
    }

    [Fact]
    public async Task reset_reopens_circuit_arms_timer_and_rethrows_when_resume_callback_fails()
    {
        var attempts = 0;
        var openDuration = TimeSpan.FromMinutes(1);
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: openDuration, onResume: _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("broker unreachable");
            }

            return ValueTask.CompletedTask;
        });

        await h.TripAsync();
        await h.WaitForPauseAsync();

        // when — manual reset fails while resuming the transport
        var act = async () => await h.Manager.ResetAsync(_Group, AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("broker unreachable");

        // then — circuit is reopened (not wedged Closed), paused again, and re-armed to recover
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.PauseCount.Should().Be(2);
        h.LastPauseEpoch.Should().BeGreaterThan(h.LastResumeEpoch);

        // Operator retry succeeds once the broker recovers, and the timer is also armed.
        var recovered = await h.Manager.ResetAsync(_Group, AbortToken);
        recovered.Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public async Task reset_failure_arms_open_timer_for_automatic_halfopen_recovery()
    {
        var attempts = 0;
        var openDuration = TimeSpan.FromMinutes(1);
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: openDuration, onResume: _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("broker unreachable");
            }

            return ValueTask.CompletedTask;
        });

        await h.TripAsync();
        await h.WaitForPauseAsync();

        var act = async () => await h.Manager.ResetAsync(_Group, AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>();
        await h.WaitForResumeAsync(); // drain the failed reset's resume event

        // when — the re-armed open timer elapses
        await h.AdvanceToHalfOpenAsync(openDuration);

        // then — automatic recovery transitions to HalfOpen and invokes resume again
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);
        h.ResumeCount.Should().Be(2);
    }

    [Fact]
    public async Task remove_consumer_and_dispose_during_halfopen_transition_do_not_throw_or_deadlock()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        CircuitBreakerStateManager? manager = null;
        Task? removalTask = null;
        var triggered = false;

        // Interleave RemoveConsumerAsync + Dispose between InFlightResumes registration and _StartResumeCallback.
        var observer = new DelegateCircuitObserver(key =>
        {
            if (
                !triggered
                && string.Equals(key, laneGroup, StringComparison.Ordinal)
                && manager!.GetState(laneGroup) == CircuitBreakerState.HalfOpen
            )
            {
                triggered = true;
                removalTask = manager.RemoveConsumerAsync(laneGroup).AsTask();
                manager.Dispose();
            }
        });

        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            observer: observer
        );
        manager = h.Manager;

        await h.TripAsync();

        // when — advancing past openDuration triggers HalfOpen, invokes observer (which removes + disposes),
        // and enters _StartResumeCallback after disposal has completed.
        var act = () =>
        {
            h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
            _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        };

        // then — no ObjectDisposedException and RemoveConsumerAsync completes instead of deadlocking
        act.Should().NotThrow();
        triggered.Should().BeTrue();
        await removalTask!.Bounded();
    }

    [Fact]
    public async Task dispose_waits_for_every_blocked_resume()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        var releaseFirst = _Tcs();
        var releaseSecond = _Tcs();
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            onResume: epoch => new ValueTask((epoch == 2 ? releaseFirst : releaseSecond).Task.Bounded())
        );

        await h.TripAsync();
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        await h.WaitForResumeAsync();

        await h.Manager.ForceOpenAsync(laneGroup, AbortToken);
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        await h.WaitForResumeAsync();

        var disposal = h.DisposeAsync().AsTask();

        disposal.IsCompleted.Should().BeFalse();
        releaseFirst.TrySetResult();
        disposal.IsCompleted.Should().BeFalse();
        releaseSecond.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task remove_group_waits_for_in_flight_resume_and_bumps_epoch()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        var releaseResume = _Tcs();
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            onResume: _ => new ValueTask(releaseResume.Task.Bounded())
        );

        await h.TripAsync();
        var openEpochBeforeRemove = h.LastPauseEpoch;
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        await h.WaitForResumeAsync();

        var removal = h.Manager.RemoveConsumerAsync(laneGroup).AsTask();
        removal.IsCompleted.Should().BeFalse();
        releaseResume.TrySetResult();
        await removal.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        h.Manager.TryGetOpenEpoch(laneGroup, out _).Should().BeFalse();

        h.RegisterCallbacks();
        await h.Manager.ForceOpenAsync(laneGroup, AbortToken);
        h.LastPauseEpoch.Should().BeGreaterThan(openEpochBeforeRemove);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task resume_callback_failure_reopens_and_pauses_the_circuit(bool viaRetryDecision)
    {
        var group = viaRetryDecision ? CircuitBreakerKeys.For(MessageLane.Queue, _Group) : _Group;
        var openDuration = viaRetryDecision ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(100);
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: openDuration, group: group, onResume: _ =>
            throw new InvalidOperationException("resume failed")
        );

        await h.TripAsync();
        await h.WaitForPauseAsync();
        h.TimeProvider.Advance(openDuration);
        if (viaRetryDecision)
        {
            _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        }

        await h.WaitForPauseAsync();
        h.Manager.GetState(group).Should().Be(CircuitBreakerState.Open);
        h.PauseCount.Should().Be(2);
    }

    [Fact]
    public async Task stale_resume_failure_does_not_reopen_or_pause_again()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        var releaseStaleResume = _Tcs();
        var staleResumeFinished = _Tcs();
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMinutes(1),
            group: laneGroup,
            onResume: async _ =>
            {
                try
                {
                    await releaseStaleResume.Task.Bounded();
                    throw new InvalidOperationException("stale resume failed");
                }
                finally
                {
                    staleResumeFinished.TrySetResult();
                }
            }
        );

        await h.TripAsync();
        h.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        _ = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        await h.WaitForResumeAsync();

        await h.Manager.ForceOpenAsync(laneGroup, AbortToken);
        releaseStaleResume.TrySetResult();
        await staleResumeFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.Open);
        h.PauseCount.Should().Be(2);
    }

    [Fact]
    public async Task dispose_blocks_on_resume_task_before_disposing_cts()
    {
        var releaseResume = _Tcs();
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Bus, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            group: laneGroup,
            onResume: _ => new ValueTask(releaseResume.Task.Bounded())
        );

        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(20));
        var probe = h.Manager.GetRetryDecision(MessageLane.Bus, _Group);

        var dispose = Task.Run(h.Dispose, AbortToken);
        await probe.ProbeOutcome!.Bounded();

        dispose.IsCompleted.Should().BeFalse("Dispose must wait for the in-flight resume");
        releaseResume.TrySetResult();
        var act = async () => await dispose.Bounded();
        await act.Should().NotThrowAsync();
    }

    // -------------------------------------------------------------------------
    // Queries, Concurrency, Caps & Disposal Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void is_open_returns_false_for_unregistered_group()
    {
        using var sut = _Create();
        sut.IsOpen("never-registered").Should().BeFalse();
    }

    [Fact]
    public async Task intent_aware_monitor_methods_translate_group_name_to_internal_key()
    {
        await using var h = _CreateHarness(failureThreshold: 1, group: "1:test.group");

        await h.TripAsync();

        h.Manager.IsOpen(MessageLane.Queue, _Group).Should().BeTrue();
        h.Manager.GetState(MessageLane.Queue, _Group).Should().Be(CircuitBreakerState.Open);
        h.Manager.GetSnapshot(MessageLane.Queue, _Group).Should().NotBeNull();

        (await h.Manager.ResetAsync(MessageLane.Queue, _Group, AbortToken)).Should().BeTrue();
        h.Manager.IsOpen(MessageLane.Queue, _Group).Should().BeFalse();
    }

    [Fact]
    public async Task report_success_async_is_noop_for_unregistered_group()
    {
        await using var sut = _Create();
        var act = async () => await sut.ReportSuccessAsync("never-registered", 0, AbortToken);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task report_failure_while_open_increments_counter_but_does_not_re_trigger_open()
    {
        await using var h = _CreateHarness(failureThreshold: 2);
        await h.TripAsync(2);
        h.PauseCount.Should().Be(1);
        h.Manager.IsOpen(_Group).Should().BeTrue();

        await h.TripAsync();

        h.PauseCount.Should().Be(1);
    }

    [Fact]
    public async Task concurrent_try_acquire_half_open_probe_allows_exactly_one_winner()
    {
        const int parallelTasks = 50;
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));

        using var barrier = new Barrier(parallelTasks);
        var results = new long?[parallelTasks];
        var tasks = Enumerable
            .Range(0, parallelTasks)
            .Select(i =>
                Task.Factory.StartNew(
                    () =>
                    {
                        barrier.SignalAndWait();
                        results[i] = h.Manager.TryAcquireHalfOpenProbe(_Group);
                    },
                    AbortToken,
                    TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            )
            .ToArray();

        await Task.WhenAll(tasks);

        results.Count(r => r is not null).Should().Be(1);
    }

    [Fact]
    public async Task open_duration_never_exceeds_max()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromSeconds(1),
            maxOpenDuration: TimeSpan.FromSeconds(4)
        );

        await h.TripAsync(10);

        h.Manager.IsOpen(_Group).Should().BeTrue();
    }

    [Fact]
    public void dispose_is_idempotent()
    {
        using var sut = _Create();

        var act = () =>
        {
            sut.Dispose();
            sut.Dispose();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public async Task dispose_concurrent_with_timer_callback_is_safe()
    {
        for (var i = 0; i < 200; i++)
        {
            await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(1));
            await h.TripAsync();

            await Task.WhenAll(Task.Run(h.Dispose, AbortToken), Task.Run(h.Dispose, AbortToken));
        }
    }

    // -------------------------------------------------------------------------
    // ResetAsync & ForceOpenAsync Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reset_returns_false_when_group_not_open(bool registerGroup)
    {
        await using var h = _CreateHarness(failureThreshold: 5, registerCallbacks: registerGroup);
        if (registerGroup)
        {
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        }

        (await h.Manager.ResetAsync(registerGroup ? _Group : "unknown.group", AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task reset_transitions_open_to_closed_invokes_resume_and_returns_true()
    {
        await using var h = _CreateHarness(failureThreshold: 1);
        await h.TripAsync();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);

        var result = await h.Manager.ResetAsync(_Group, AbortToken);

        result.Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        h.Manager.IsOpen(_Group).Should().BeFalse();
        h.ResumeCount.Should().Be(1);
    }

    [Fact]
    public async Task reset_resets_escalation_level()
    {
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromMilliseconds(20),
            maxOpenDuration: TimeSpan.FromSeconds(60)
        );
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));
        await h.Manager.ReportFailureAsync(_Group, h.AcquireProbe(), new TimeoutException(), AbortToken);

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().BeGreaterThan(1);

        (await h.Manager.ResetAsync(_Group, AbortToken)).Should().BeTrue();
        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task force_open_transitions_to_open_without_incrementing_escalation(bool fromHalfOpen)
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));
        if (fromHalfOpen)
        {
            await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);
        }
        else
        {
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        }

        var escalationBefore = h.Manager.GetSnapshot(_Group)!.EscalationLevel;
        var pausesBefore = h.PauseCount;

        var result = await h.Manager.ForceOpenAsync(_Group, AbortToken);

        result.Should().BeTrue();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.Manager.IsOpen(_Group).Should().BeTrue();
        h.PauseCount.Should().Be(pausesBefore + 1);
        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().Be(escalationBefore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task force_open_returns_false_when_unknown_or_already_open(bool alreadyOpen)
    {
        await using var h = _CreateHarness(failureThreshold: 1, registerCallbacks: alreadyOpen);
        if (alreadyOpen)
        {
            await h.TripAsync();
            h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        }

        (await h.Manager.ForceOpenAsync(alreadyOpen ? _Group : "unknown.group", AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task control_operation_throws_and_leaves_state_untouched_when_token_already_canceled(bool isReset)
    {
        await using var h = _CreateHarness(failureThreshold: 1);
        var expectedState = CircuitBreakerState.Closed;
        if (isReset)
        {
            await h.TripAsync();
            expectedState = CircuitBreakerState.Open;
        }

        h.Manager.GetState(_Group).Should().Be(expectedState);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () =>
        {
            if (isReset)
            {
                await h.Manager.ResetAsync(_Group, cts.Token);
            }
            else
            {
                await h.Manager.ForceOpenAsync(_Group, cts.Token);
            }
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        h.Manager.GetState(_Group).Should().Be(expectedState);
    }

    // -------------------------------------------------------------------------
    // Input Validation Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("IsOpen", true)]
    [InlineData("IsOpen", false)]
    [InlineData("GetState", true)]
    [InlineData("GetState", false)]
    [InlineData("GetSnapshot", true)]
    [InlineData("GetSnapshot", false)]
    public void query_methods_validate_group_name(string method, bool isNull)
    {
        using var sut = _Create();
        var groupName = isNull ? null! : new string('x', 257);

        Action act = method switch
        {
            "IsOpen" => () => sut.IsOpen(groupName),
            "GetState" => () => sut.GetState(groupName),
            _ => () => sut.GetSnapshot(groupName),
        };

        if (isNull)
        {
            act.Should().Throw<ArgumentNullException>();
        }
        else
        {
            act.Should().Throw<ArgumentOutOfRangeException>();
        }
    }

    [Theory]
    [InlineData("ResetAsync", true, 513)]
    [InlineData("ResetAsync", false, 513)]
    [InlineData("ForceOpenAsync", true, 257)]
    [InlineData("ForceOpenAsync", false, 257)]
    public async Task control_methods_validate_group_name(string method, bool isNull, int overLength)
    {
        await using var sut = _Create();
        var groupName = isNull ? null! : new string('x', overLength);

        var act = async () =>
        {
            if (string.Equals(method, "ResetAsync", StringComparison.Ordinal))
            {
                await sut.ResetAsync(groupName, AbortToken);
            }
            else
            {
                await sut.ForceOpenAsync(groupName, AbortToken);
            }
        };

        if (isNull)
        {
            await act.Should().ThrowAsync<ArgumentNullException>();
        }
        else
        {
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    // -------------------------------------------------------------------------
    // GetSnapshot Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void get_snapshot_returns_null_for_unknown_group()
    {
        using var sut = _Create();
        sut.GetSnapshot("never-registered").Should().BeNull();
    }

    [Fact]
    public void get_snapshot_returns_closed_state_for_new_group()
    {
        using var h = _CreateHarness();

        var snapshot = h.Manager.GetSnapshot(_Group);

        snapshot.Should().NotBeNull();
        snapshot!.State.Should().Be(CircuitBreakerState.Closed);
        snapshot.EscalationLevel.Should().Be(0);
        snapshot.OpenedAt.Should().BeNull();
        snapshot.EstimatedRemainingOpenDuration.Should().BeNull();
        snapshot.ConsecutiveFailures.Should().Be(0);
        snapshot.FailureThreshold.Should().Be(5);
        snapshot.EffectiveOpenDuration.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(10)]
    public async Task get_snapshot_returns_open_state_with_timing_and_effective_duration(int openSeconds)
    {
        var openDuration = TimeSpan.FromSeconds(openSeconds);
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: openDuration);
        await h.TripAsync();

        var snapshot = h.Manager.GetSnapshot(_Group);

        snapshot.Should().NotBeNull();
        snapshot!.State.Should().Be(CircuitBreakerState.Open);
        snapshot.OpenedAt.Should().NotBeNull();
        snapshot.EffectiveOpenDuration.Should().Be(openDuration);
        snapshot.EstimatedRemainingOpenDuration.Should().NotBeNull();
        snapshot.EstimatedRemainingOpenDuration!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        snapshot.EstimatedRemainingOpenDuration.Value.Should().BeLessThanOrEqualTo(openDuration);
    }

    [Fact]
    public async Task get_snapshot_remaining_duration_is_positive_and_bounded()
    {
        var openDuration = TimeSpan.FromSeconds(10);
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: openDuration);
        await h.TripAsync();

        var snapshot1 = h.Manager.GetSnapshot(_Group);
        h.TimeProvider.Advance(TimeSpan.FromMilliseconds(50));
        var snapshot2 = h.Manager.GetSnapshot(_Group);

        snapshot1!.EstimatedRemainingOpenDuration.Should().NotBeNull();
        snapshot2!.EstimatedRemainingOpenDuration.Should().NotBeNull();
        snapshot1.EstimatedRemainingOpenDuration!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        snapshot2.EstimatedRemainingOpenDuration!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        snapshot1.EstimatedRemainingOpenDuration.Value.Should().BeLessThanOrEqualTo(openDuration);
        snapshot2.EstimatedRemainingOpenDuration.Value.Should().BeLessThanOrEqualTo(openDuration);
        snapshot2
            .EstimatedRemainingOpenDuration.Value.Should()
            .BeLessThan(snapshot1.EstimatedRemainingOpenDuration.Value);
    }

    [Fact]
    public async Task get_snapshot_includes_consecutive_failures_and_threshold()
    {
        await using var h = _CreateHarness(failureThreshold: 5);
        await h.TripAsync(3);

        var snapshot = h.Manager.GetSnapshot(_Group);

        snapshot.Should().NotBeNull();
        snapshot!.ConsecutiveFailures.Should().Be(3);
        snapshot.FailureThreshold.Should().Be(5);
    }

    // -------------------------------------------------------------------------
    // RegisterKnownConsumers & Cap Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task known_groups_rejects_unknown_group_after_registration()
    {
        await using var sut = _Create(failureThreshold: 1);
        sut.RegisterKnownConsumers(["group.a", "group.b"]);

        await sut.ReportFailureAsync("unknown.group", 0, new TimeoutException(), AbortToken);

        var allStates = sut.GetAllStates();
        allStates.Should().NotContain(kvp => kvp.Key == "unknown.group");
        allStates.Should().Contain(kvp => kvp.Key == "group.a");
        allStates.Should().Contain(kvp => kvp.Key == "group.b");
    }

    [Fact]
    public async Task max_tracked_groups_cap_prevents_unbounded_growth()
    {
        await using var sut = _Create(failureThreshold: 1);
        for (var i = 0; i < 1000; i++)
        {
            sut.RegisterConsumerCallbacks(
                $"group.{i}",
                onPause: _ => ValueTask.CompletedTask,
                onResume: _ => ValueTask.CompletedTask
            );
        }

        sut.GetAllStates().Count.Should().Be(1000);

        await sut.ReportFailureAsync("overflow.group", 0, new TimeoutException(), AbortToken);

        sut.GetAllStates().Count.Should().Be(1000);
        sut.GetAllStates().Should().NotContain(kvp => kvp.Key == "overflow.group");
    }

    [Fact]
    public void known_groups_returns_empty_set_before_registration()
    {
        using var sut = _Create();
        sut.KnownConsumers.Should().NotBeNull();
        sut.KnownConsumers.Should().BeEmpty();
    }

    [Fact]
    public void known_groups_returns_registered_groups_after_registration()
    {
        using var sut = _Create();
        sut.RegisterKnownConsumers(["group.a", "group.b"]);

        sut.KnownConsumers.Should().HaveCount(2);
        sut.KnownConsumers.Should().Contain("group.a");
        sut.KnownConsumers.Should().Contain("group.b");
    }

    // -------------------------------------------------------------------------
    // AbortHalfOpenProbeAsync Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task abort_halfopen_probe_transitions_back_to_open_preserving_history()
    {
        await using var h = _CreateHarness(failureThreshold: 1, openDuration: TimeSpan.FromMilliseconds(30));
        await h.TripToHalfOpenAsync(TimeSpan.FromMilliseconds(30));
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.HalfOpen);

        var escalationBefore = h.Manager.GetSnapshot(_Group)!.EscalationLevel;
        escalationBefore.Should().Be(1);

        await h.Manager.AbortHalfOpenProbeAsync(_Group);

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        h.Manager.IsOpen(_Group).Should().BeTrue();
        h.Manager.GetSnapshot(_Group)!.EscalationLevel.Should().Be(escalationBefore);
    }

    [Fact]
    public async Task abort_halfopen_probe_is_noop_when_not_in_halfopen()
    {
        await using var h = _CreateHarness(failureThreshold: 1);

        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);
        await h.Manager.AbortHalfOpenProbeAsync(_Group);
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Closed);

        await h.TripAsync();
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
        await h.Manager.AbortHalfOpenProbeAsync(_Group);
        h.Manager.GetState(_Group).Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task should_clamp_next_probe_at_and_complete_transitions_near_date_time_offset_max_value()
    {
        var laneGroup = CircuitBreakerKeys.For(MessageLane.Queue, _Group);
        await using var h = _CreateHarness(
            failureThreshold: 1,
            openDuration: TimeSpan.FromSeconds(30),
            group: laneGroup,
            startTime: DateTimeOffset.MaxValue - TimeSpan.FromSeconds(5)
        );

        // when — trip near DateTimeOffset.MaxValue
        await h.TripAsync();

        // then — transition completes with pause and clamped NextProbeAt instead of overflowing inside the lock
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.Open);
        h.PauseCount.Should().Be(1);
        var deferred = h.Manager.GetRetryDecision(MessageLane.Queue, _Group);
        deferred.Kind.Should().Be(CircuitRetryDecisionKind.Defer);
        deferred.NextProbeAt.Should().Be(DateTimeOffset.MaxValue);

        // Reset and force-open at exact DateTimeOffset.MaxValue
        await h.Manager.ResetAsync(laneGroup, AbortToken);
        h.TimeProvider.Advance(TimeSpan.FromSeconds(5));
        (await h.Manager.ForceOpenAsync(laneGroup, AbortToken)).Should().BeTrue();
        h.Manager.GetState(laneGroup).Should().Be(CircuitBreakerState.Open);
        h.PauseCount.Should().Be(2);
        h.Manager.GetRetryDecision(MessageLane.Queue, _Group).NextProbeAt.Should().Be(DateTimeOffset.MaxValue);
    }
}
