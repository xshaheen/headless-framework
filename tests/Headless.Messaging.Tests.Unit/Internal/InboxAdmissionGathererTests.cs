// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.Internal;

/// <summary>
/// How deliveries of a batch consumer share one inbox write: which of them leave together, and what each one hears when
/// the write succeeds, fails for all of them, or fails because of one.
/// </summary>
public sealed class InboxAdmissionGathererTests : TestBase
{
    private static readonly InboxAdmissionGroupKey _Key = new("orders.placed", "orders.projection", "1", null, 0);

    private readonly TimerSignalingFakeTimeProvider _clock = new(
        new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)
    );

    private readonly ConcurrentQueue<string[]> _writes = new();
    private readonly Channel<string[]> _started = Channel.CreateUnbounded<string[]>();
    private readonly InboxAdmissionGatherer _sut;

    private CancellationToken _hostShutdownToken = CancellationToken.None;
    private long _failuresInARow;

    // Runs inside each write, before it answers.
    private Func<string[], Task> _onWrite = static _ => Task.CompletedTask;

    public InboxAdmissionGathererTests()
    {
        var storage = Substitute.For<IDataStorage>();
        storage
            .AdmitReceivedMessagesAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => _WriteAsync(call.Arg<IReadOnlyList<MediumMessage>>()));
        _sut = _CreateSut(storage);
    }

    [Fact]
    public async Task should_write_a_delivery_at_once_when_no_write_runs()
    {
        // when: one delivery after another, each finding the consumer idle
        var first = await _AdmitAsync("m-1");
        var second = await _AdmitAsync("m-2");

        // then: each left alone, and nothing waited on a clock
        _writes.Should().BeEquivalentTo([new[] { "m-1" }, ["m-2"]], options => options.WithStrictOrdering());
        first.Result!.Message.Origin.Id.Should().Be("m-1");
        second.Result!.Message.Origin.Id.Should().Be("m-2");
        _clock.TimersCreated.Should().Be(0);
    }

    [Fact]
    public async Task should_write_the_deliveries_that_arrive_during_a_write_together_and_answer_each_with_its_own_row()
    {
        // given
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-1");
        await _NextWriteAsync();

        // when
        var waiting = new[] { "m-2", "m-3", "m-4" }.Select(id => _AdmitAsync(id)).ToArray();

        // then: nothing is answered before the write that stores it returns
        waiting.Should().OnlyContain(task => !task.IsCompleted);
        first.IsCompleted.Should().BeFalse();
        release.SetResult();
        (await first.Bounded()).Result!.Message.Origin.Id.Should().Be("m-1");
        var outcomes = await Task.WhenAll(waiting).Bounded();
        outcomes.Select(static outcome => outcome.Result!.Message.Origin.Id).Should().Equal("m-2", "m-3", "m-4");
        _writes.Should().HaveCount(2);
        _writes.Last().Should().Equal("m-2", "m-3", "m-4");
    }

    [Fact]
    public async Task should_never_write_deliveries_of_two_consumers_or_two_circuit_epochs_together()
    {
        // given
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-1");
        await _NextWriteAsync();

        // when: neither shares the running write's key, so neither waits for it
        await _AdmitAsync("probe", _Key with { CircuitEpoch = 1 }).Bounded();
        await _AdmitAsync("other", _Key with { ConsumerIdentity = "orders.audit" }).Bounded();

        // then
        first.IsCompleted.Should().BeFalse();
        release.SetResult();
        await first.Bounded();
        _writes.Should().OnlyContain(write => write.Length == 1);
    }

    [Fact]
    public async Task should_split_the_waiting_deliveries_at_the_largest_group()
    {
        // given
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-0");
        await _NextWriteAsync();

        // when: one delivery more than a group holds is waiting
        var waiting = Enumerable
            .Range(1, InboxAdmissionGatherer.MaxGroupSize + 1)
            .Select(i => _AdmitAsync($"m-{i}"))
            .ToArray();
        release.SetResult();
        await Task.WhenAll([first, .. waiting]).Bounded();

        // then
        _writes.Select(static write => write.Length).Should().Equal(1, InboxAdmissionGatherer.MaxGroupSize, 1);
        _writes.SelectMany(static write => write).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_split_the_waiting_deliveries_at_the_content_limit_and_write_a_larger_one_alone()
    {
        // given
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-0");
        await _NextWriteAsync();
        const int half = (int)(InboxAdmissionGatherer.MaxGroupContentLength / 2);

        // when: two halves fill a group exactly; the next exceeds the limit on its own
        var waiting = new[]
        {
            _AdmitAsync("half-1", contentLength: half),
            _AdmitAsync("half-2", contentLength: half),
            _AdmitAsync("large", contentLength: (2 * half) + 1),
            _AdmitAsync("small"),
        };
        release.SetResult();
        await Task.WhenAll([first, .. waiting]).Bounded();

        // then
        _writes
            .Skip(1)
            .Should()
            .BeEquivalentTo([new[] { "half-1", "half-2" }, ["large"], ["small"]], o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task should_fail_every_delivery_and_report_once_when_the_store_is_away()
    {
        // given: a group of three waits behind a write, then the store goes away for good
        var outage = new TimeoutException("store away");
        var waiting = await _GatherThreeAsync(_ => Task.FromException(outage));

        // when: the group's in-process retries run out
        var outcomes = await _RunRetriesAsync(waiting);

        // then: the rows were never tried one by one, which would have waited out one timeout each
        outcomes.Should().OnlyContain(outcome => outcome.Result == null && outcome.Failure == outage);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
        _writes.Skip(1).Should().HaveCount(1 + RedeliveryBackoff.AdmissionRetries);
        _writes.Skip(1).Should().OnlyContain(write => write.Length == 3);
    }

    [Fact]
    public async Task should_store_the_neighbours_of_a_row_the_store_refuses_and_fail_only_that_row()
    {
        // given
        var refused = new InvalidOperationException("m-3 cannot be stored");
        var waiting = await _GatherThreeAsync(ids =>
            ids.Contains("m-3") ? Task.FromException(refused) : Task.CompletedTask
        );

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then
        outcomes[0].Result!.Message.Origin.Id.Should().Be("m-2");
        outcomes[2].Result!.Message.Origin.Id.Should().Be("m-4");
        outcomes
            .Should()
            .HaveElementAt(1, new GatheredAdmission(Result: null, refused, Reports: true, FailuresInARow: 1));
        _writes.TakeLast(3).Should().BeEquivalentTo([new[] { "m-2" }, ["m-3"], ["m-4"]], o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task should_report_once_when_no_row_of_a_refused_group_can_be_stored()
    {
        // given
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new InvalidOperationException("refused")));

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then
        outcomes.Should().OnlyContain(outcome => outcome.Failure is InvalidOperationException);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
    }

    [Theory]
    [InlineData("m-3")]
    [InlineData("m-2")]
    public async Task should_stop_trying_rows_one_by_one_and_report_the_outage_once_when_the_store_goes_away(
        string lost
    )
    {
        // given: the group is refused, then the store goes away while its rows are tried one by one
        var waiting = await _GatherThreeAsync(ids =>
            ids.Length > 1 ? Task.FromException(new InvalidOperationException("refused"))
            : string.Equals(ids[0], lost, StringComparison.Ordinal)
                ? Task.FromException(new TimeoutException("store away"))
            : Task.CompletedTask
        );

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then: the rows behind the lost one failed with it, untried
        _writes.Last().Should().Equal(lost);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
        outcomes[^1].Failure.Should().BeOfType<TimeoutException>();
        outcomes
            .Count(static outcome => outcome.Result != null)
            .Should()
            .Be(string.Equals(lost, "m-3", StringComparison.Ordinal) ? 1 : 0);
    }

    [Fact]
    public async Task should_hand_every_delivery_back_without_another_write_when_the_host_stops_during_the_retries()
    {
        // given: a refused group waiting for its first retry
        using var stopping = new CancellationTokenSource();
        _hostShutdownToken = stopping.Token;
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new InvalidOperationException("refused")));
        await _clock.WaitForTimerAsync(AbortToken).Bounded();
        var writes = _writes.Count;

        // when
        await stopping.CancelAsync();

        // then
        var outcomes = await Task.WhenAll(waiting).Bounded();
        outcomes.Should().OnlyContain(outcome => outcome.Failure is OperationCanceledException);
        _writes.Should().HaveCount(writes);
    }

    [Fact]
    public async Task should_write_the_next_delivery_after_a_group_failed()
    {
        // given
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new TimeoutException("store away")));
        await _RunRetriesAsync(waiting);

        // when: the store is back
        _onWrite = static _ => Task.CompletedTask;
        var next = await _AdmitAsync("m-5").Bounded();

        // then
        next.Failure.Should().BeNull();
        _writes.Last().Should().Equal("m-5");
    }

    [Fact]
    public async Task should_fail_the_delivery_when_the_storage_returns_no_result_for_it()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .AdmitReceivedMessagesAsync(null!, null!, null!, null!, null, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult<IReadOnlyList<InboxAdmissionResult>>([]));
        var sut = _CreateSut(storage);

        // when
        var admission = sut.AdmitAsync(_Key, _Message("m-1", contentLength: 2), AbortToken).AsTask();
        await _clock.AdvanceUntilAsync(() => admission.IsCompleted, TimeSpan.FromSeconds(1), AbortToken).Bounded();

        // then: never taken for stored
        (await admission).Failure.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task should_report_once_when_a_row_is_refused_and_the_store_then_goes_away()
    {
        // given: the group is refused, then m-2 is refused alone, then the store goes away at m-3
        var waiting = await _GatherThreeAsync(static ids =>
            Task.FromException(
                string.Equals(ids[0], "m-3", StringComparison.Ordinal)
                    ? new TimeoutException("store away")
                    : new InvalidOperationException("refused")
            )
        );

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then: no row got in, so both faults are one failure of the store
        outcomes.Should().OnlyContain(static outcome => outcome.Result == null);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
        outcomes[0].Failure.Should().BeOfType<InvalidOperationException>();
        outcomes[2].Failure.Should().BeOfType<TimeoutException>();
        _writes.Last().Should().Equal("m-3");
    }

    [Fact]
    public async Task should_try_one_row_only_when_a_sql_server_command_times_out()
    {
        // given: SqlClient reports its command timeout as error -2, which is not transient
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new SqlException(-2)));

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then: the group is split, and the first row's timeout answers for the rest
        _writes.Skip(1 + 1 + RedeliveryBackoff.AdmissionRetries).Should().ContainSingle().Which.Should().Equal("m-2");
        outcomes.Should().OnlyContain(static outcome => outcome.Failure is SqlException);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
    }

    [Fact]
    public async Task should_try_one_row_only_when_its_write_fails_slowly_whatever_the_store_throws()
    {
        // given: an exhausted connection pool, which SqlClient reports as an InvalidOperationException after a wait
        var waiting = await _GatherThreeAsync(ids =>
        {
            if (ids.Length == 1)
            {
                _clock.Advance(InboxAdmissionGatherer.SlowFailure);
            }

            return Task.FromException(new InvalidOperationException("no connection in time"));
        });
        await _clock.WhenTimersCreated(1).Bounded();
        var behind = _AdmitAsync("m-5");

        // when
        var outcomes = await _RunRetriesAsync([.. waiting, behind]);

        // then: the first row's wait answers for the rest of the group and for the delivery behind it
        _writes.Skip(1 + 1 + RedeliveryBackoff.AdmissionRetries).Should().ContainSingle().Which.Should().Equal("m-2");
        outcomes.Should().OnlyContain(static outcome => outcome.Failure is InvalidOperationException);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
    }

    [Fact]
    public async Task should_report_a_refused_row_and_a_later_outage_apart_when_another_row_got_in()
    {
        // given: alone, m-2 is stored, m-3 is refused, and the store goes away at m-4
        var waiting = await _GatherThreeAsync(static ids =>
            ids switch
            {
                ["m-2"] => Task.CompletedTask,
                ["m-4"] => Task.FromException(new TimeoutException("store away")),
                _ => Task.FromException(new InvalidOperationException("refused")),
            }
        );

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then: the store worked for m-2, so m-3 is at fault itself; both failed deliveries wait equally long
        outcomes.Select(static outcome => outcome.Reports).Should().Equal(false, true, true);
        outcomes.Select(static outcome => outcome.FailuresInARow).Should().Equal(0, 2, 2);
    }

    [Fact]
    public async Task should_fail_the_deliveries_behind_a_group_that_an_outage_failed_without_writing_them()
    {
        // given: a group in its retries, and one more delivery behind it
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new TimeoutException("store away")));
        await _clock.WhenTimersCreated(1).Bounded();
        var behind = _AdmitAsync("m-5");

        // when
        var outcomes = await _RunRetriesAsync([.. waiting, behind]);

        // then: every delivery waits as long before its redelivery, for one counted failure
        _writes.Should().NotContain(static write => write.Contains("m-5"));
        outcomes.Should().OnlyContain(static outcome => outcome.Failure is TimeoutException);
        outcomes.Should().OnlyContain(static outcome => outcome.FailuresInARow == 1);
        outcomes.Count(static outcome => outcome.Reports).Should().Be(1);
        _failuresInARow.Should().Be(1);
    }

    [Fact]
    public async Task should_still_write_the_deliveries_behind_a_group_the_store_refused()
    {
        // given
        var waiting = await _GatherThreeAsync(static ids =>
            ids.Contains("m-3")
                ? Task.FromException(new InvalidOperationException("m-3 cannot be stored"))
                : Task.CompletedTask
        );
        await _clock.WhenTimersCreated(1).Bounded();
        var behind = _AdmitAsync("m-5");

        // when
        var outcomes = await _RunRetriesAsync([.. waiting, behind]);

        // then
        outcomes[^1].Failure.Should().BeNull();
        _writes.Last().Should().Equal("m-5");
    }

    [Fact]
    public async Task should_hand_back_the_deliveries_behind_a_failed_group_when_the_host_stops()
    {
        // given: a refused group waiting for its first retry, and one more delivery behind it
        using var stopping = new CancellationTokenSource();
        _hostShutdownToken = stopping.Token;
        var waiting = await _GatherThreeAsync(static _ => Task.FromException(new InvalidOperationException("refused")));
        await _clock.WaitForTimerAsync(AbortToken).Bounded();
        var behind = _AdmitAsync("m-5");

        // when
        await stopping.CancelAsync();

        // then
        await Task.WhenAll(waiting).Bounded();
        (await behind.Bounded()).Failure.Should().BeAssignableTo<OperationCanceledException>();
        _writes.Should().NotContain(static write => write.Contains("m-5"));
    }

    [Fact]
    public async Task should_stop_trying_rows_one_by_one_when_the_host_stops()
    {
        // given: the host stops while the first row of a refused group is stored alone
        using var stopping = new CancellationTokenSource();
        _hostShutdownToken = stopping.Token;
        var waiting = await _GatherThreeAsync(ids =>
            ids.Length > 1 ? Task.FromException(new InvalidOperationException("refused")) : stopping.CancelAsync()
        );

        // when
        var outcomes = await _RunRetriesAsync(waiting);

        // then: the row that was stored keeps its result
        outcomes[0].Result!.Message.Origin.Id.Should().Be("m-2");
        outcomes.Skip(1).Should().OnlyContain(static outcome => outcome.Failure is OperationCanceledException);
        _writes.Last().Should().Equal("m-2");
    }

    [Fact]
    public async Task should_refuse_an_invalid_delivery_before_it_joins_a_group()
    {
        // given
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-1");
        await _NextWriteAsync();
        var invalid = _Message("m-2", contentLength: 2);
        invalid.Origin.Headers[MessagingHeaders.TenantId] = new string('t', MessageOptions.TenantIdMaxLength + 1);

        // when
        var refused = _sut.AdmitAsync(_Key, invalid, _hostShutdownToken).AsTask();
        var valid = _AdmitAsync("m-3");

        // then: it is answered at once, and its neighbour is stored at the first attempt
        var outcome = await refused.Bounded();
        outcome.Failure.Should().BeAssignableTo<ArgumentException>();
        outcome.Reports.Should().BeTrue();
        outcome.FailuresInARow.Should().Be(1);
        release.SetResult();
        await Task.WhenAll(first, valid).Bounded();
        _writes.Should().BeEquivalentTo([new[] { "m-1" }, ["m-3"]], options => options.WithStrictOrdering());
    }

    private InboxAdmissionGatherer _CreateSut(IDataStorage storage) =>
        new(storage, _clock, NullLogger.Instance, () => Interlocked.Increment(ref _failuresInARow));

    /// <summary>Lets one write through, and has <c>m-2</c> to <c>m-4</c> wait behind it as the next group.</summary>
    private async Task<Task<GatheredAdmission>[]> _GatherThreeAsync(Func<string[], Task> onGroupWrite)
    {
        var release = _HoldFirstWrite();
        var first = _AdmitAsync("m-1");
        await _NextWriteAsync();
        var waiting = new[] { "m-2", "m-3", "m-4" }.Select(id => _AdmitAsync(id)).ToArray();
        _onWrite = onGroupWrite;
        release.SetResult();
        await first.Bounded();

        return waiting;
    }

    private async Task<GatheredAdmission[]> _RunRetriesAsync(Task<GatheredAdmission>[] waiting)
    {
        var all = Task.WhenAll(waiting);
        await _clock.AdvanceUntilAsync(() => all.IsCompleted, TimeSpan.FromSeconds(1), AbortToken).Bounded();

        return await all;
    }

    private TaskCompletionSource _HoldFirstWrite()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onWrite = _ =>
        {
            _onWrite = static _ => Task.CompletedTask;
            return release.Task;
        };

        return release;
    }

    private Task<string[]> _NextWriteAsync() => _started.Reader.ReadAsync(AbortToken).AsTask().Bounded();

    private Task<GatheredAdmission> _AdmitAsync(string id, InboxAdmissionGroupKey? key = null, int contentLength = 2) =>
        _sut.AdmitAsync(key ?? _Key, _Message(id, contentLength), _hostShutdownToken).AsTask();

    private async ValueTask<IReadOnlyList<InboxAdmissionResult>> _WriteAsync(IReadOnlyList<MediumMessage> messages)
    {
        string[] ids = [.. messages.Select(static message => message.Origin.Id)];
        _writes.Enqueue(ids);
        var onWrite = _onWrite(ids);
        _started.Writer.TryWrite(ids);
        await onWrite.ConfigureAwait(false);

        return [.. messages.Select(static m => new InboxAdmissionResult(InboxAdmissionDisposition.Winner, m))];
    }

    private static MediumMessage _Message(string id, int contentLength) =>
        new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [MessagingHeaders.MessageId] = id },
                value: null
            ),
            Content = new string('x', contentLength),
            Lane = MessageLane.Queue,
        };
}
