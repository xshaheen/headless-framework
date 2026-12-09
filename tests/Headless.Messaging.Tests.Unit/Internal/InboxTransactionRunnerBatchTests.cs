// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Internal;

#pragma warning disable CA2000 // False positive: the fake attempt is handed to the runner, which disposes every attempt it begins.

/// <summary>
/// The batch form of the inbox attempt protocol: every row's outcome joins the attempt's transaction, so the handler's
/// writes and the rows' outcomes commit together or not at all, and a refused row rolls the whole batch back.
/// </summary>
public sealed class InboxTransactionRunnerBatchTests : TestBase
{
    private readonly List<string> _calls = [];
    private readonly ITransactionalInboxStorage _storage = Substitute.For<ITransactionalInboxStorage>();
    private readonly IDeliveryCoordinationResolver _resolver = Substitute.For<IDeliveryCoordinationResolver>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly DbTransaction _transaction = Substitute.For<DbTransaction>();
    private readonly MediumMessage[] _rows = [_CreateRow(), _CreateRow(), _CreateRow()];
    private readonly List<IReadOnlyList<ReceiveRetryStateChange>> _failureWrites = [];
    private ReceivedInboxBatchProbe? _probed;

    public InboxTransactionRunnerBatchTests()
    {
        _resolver.Resolve(_unitOfWork).Returns(DeliveryCoordination.Compatible(_unitOfWork, _transaction));
        _CompleteReturns(static _ => true);
        _storage
            .ChangeReceiveRetryStatesAsync(
                Arg.Any<IReadOnlyList<ReceiveRetryStateChange>>(),
                _transaction,
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var changes = call.Arg<IReadOnlyList<ReceiveRetryStateChange>>();
                _failureWrites.Add(changes);
                _calls.Add("fail-rows");

                // As the store does: an applied write that carries a witness leaves it as the row's attempt.
                foreach (var change in changes)
                {
                    if (change.SettleWitness is { } witness)
                    {
                        change.Message.InboxAttemptFence = change.Message.InboxAttemptFence! with
                        {
                            AttemptId = witness,
                        };
                    }
                }

                return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>([
                    .. changes.Select(static change => _Applied(change.Message.StorageId)),
                ]);
            });
        _storage
            .ProbeReceivedInboxBatchCommitAsync(Arg.Any<ReceivedInboxBatchProbe>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _probed = call.Arg<ReceivedInboxBatchProbe>();
                _calls.Add("probe");
                return ValueTask.FromResult(InboxCommitProbe.Indeterminate);
            });
        _unitOfWork.CompleteAsync(Arg.Any<CancellationToken>()).Returns(_ => _Record("drain"));
        _unitOfWork.RollbackAsync().Returns(_ => _Record("unit-rollback"));
    }

    [Fact]
    public async Task should_write_no_row_and_not_commit_when_the_handler_throws()
    {
        // given
        var runner = new TestRunner(this, new FakeAttempt(this));

        // when
        var act = () =>
            runner.ExecuteBatchAsync(
                _rows,
                (_, _) =>
                {
                    _calls.Add("handler");
                    throw new InvalidOperationException("handler");
                },
                AbortToken
            );

        // then: the handler's writes and every row's outcome are rolled back together
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler");
        _calls.Should().Equal("begin", "handler", "dispose");
    }

    [Fact]
    public async Task should_roll_back_every_row_and_restore_their_fences_when_the_store_refuses_one_completion()
    {
        // given: another host advanced the second row, so its completion is refused
        var refused = _rows[1].StorageId;
        _CompleteReturns(id => id != refused);
        var fences = _rows.Select(static row => row.InboxAttemptFence).ToArray();
        var runner = new TestRunner(this, new FakeAttempt(this));

        // when: the handler failed the third row, so a failure write would follow the completions
        var act = () =>
            runner.ExecuteBatchAsync(
                _rows,
                (_, _) => _Settle(completed: [_rows[0], _rows[1]], failed: [_rows[2]]),
                AbortToken
            );

        // then: nothing commits, not even the rows the store accepted, and the failed row is never written
        (await act.Should().ThrowAsync<StaleInboxAttemptException>()).WithMessage($"*{refused}*");
        _calls.Should().NotContain("commit").And.NotContain("fail-rows");
        _calls.Should().EndWith("dispose");
        _rows.Select(static row => row.InboxAttemptFence).Should().Equal(fences);
    }

    [Fact]
    public async Task should_roll_back_every_row_when_the_store_refuses_one_failure_write()
    {
        // given
        _storage
            .ChangeReceiveRetryStatesAsync(
                Arg.Any<IReadOnlyList<ReceiveRetryStateChange>>(),
                _transaction,
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>([
                    .. call.Arg<IReadOnlyList<ReceiveRetryStateChange>>()
                        .Select(static change => new ReceivedRowResult
                        {
                            StorageId = change.Message.StorageId,
                            Outcome = ReceivedRowOutcome.Stale,
                        }),
                ])
            );
        var runner = new TestRunner(this, new FakeAttempt(this));

        // when
        var act = () =>
            runner.ExecuteBatchAsync(
                _rows,
                (_, _) => _Settle(completed: [_rows[0], _rows[1]], failed: [_rows[2]]),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<StaleInboxAttemptException>();
        _calls.Should().NotContain("commit");
    }

    [Fact]
    public async Task should_complete_and_fail_rows_in_the_attempt_transaction_then_commit_once()
    {
        // given
        var runner = new TestRunner(this, new FakeAttempt(this));

        // when
        await runner.ExecuteBatchAsync(
            _rows,
            (_, _) => _Settle(completed: [_rows[0], _rows[2]], failed: [_rows[1]]),
            AbortToken
        );

        // then: one transaction carries both writes, and a completed row already proves the commit, so no witness
        _calls.Should().Equal("begin", "handler", "flush", "complete", "fail-rows", "commit", "drain", "dispose");
        await _storage
            .Received(1)
            .CompleteReceivedInboxesAsync(
                Arg.Is<IReadOnlyList<MediumMessage>>(rows => rows.SequenceEqual(new[] { _rows[0], _rows[2] })),
                _transaction,
                Arg.Any<CancellationToken>()
            );
        _failureWrites
            .Should()
            .ContainSingle()
            .Which.Should()
            .OnlyContain(static change => change.SettleWitness == null);
    }

    [Fact]
    public async Task should_commit_a_batch_whose_rows_all_failed_with_a_witness_on_each_row()
    {
        // given
        var runner = new TestRunner(this, new FakeAttempt(this));

        // when: the handler returned but failed every row
        await runner.ExecuteBatchAsync(_rows, (_, _) => _Settle(completed: [], failed: _rows), AbortToken);

        // then: the handler's writes commit, and each failed row records a distinct witness
        _calls.Should().Equal("begin", "handler", "flush", "fail-rows", "commit", "drain", "dispose");
        await _storage
            .DidNotReceive()
            .CompleteReceivedInboxesAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<DbTransaction>(),
                Arg.Any<CancellationToken>()
            );
        var witnesses = _failureWrites.Should().ContainSingle().Which.Select(static change => change.SettleWitness);
        witnesses.Should().OnlyContain(static witness => witness != null).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_report_success_when_the_commit_faults_but_the_probe_reads_a_witness()
    {
        // given: the commit reply is lost and every row was failed, so only the witnesses can show the commit
        _storage
            .ProbeReceivedInboxBatchCommitAsync(Arg.Any<ReceivedInboxBatchProbe>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _probed = call.Arg<ReceivedInboxBatchProbe>();
                _calls.Add("probe");
                return ValueTask.FromResult(InboxCommitProbe.Committed);
            });
        var runner = new TestRunner(this, new FakeAttempt(this) { CommitFault = new TimeoutException("reply lost") });

        // when
        await runner.ExecuteBatchAsync(_rows, (_, _) => _Settle(completed: [], failed: _rows), AbortToken);

        // then
        _calls.Should().ContainInConsecutiveOrder("commit", "probe", "drain");
        _probed!.Completed.Should().BeEmpty();
        _probed
            .Witnessed.Should()
            .Equal(_failureWrites[0], static (fence, change) => fence.AttemptId == change.SettleWitness);
    }

    [Fact]
    public async Task should_probe_the_completed_rows_and_restore_every_fence_when_a_faulted_commit_rolled_back()
    {
        // given
        var fences = _rows.Select(static row => row.InboxAttemptFence).ToArray();
        var runner = new TestRunner(
            this,
            new FakeAttempt(this) { CommitFault = new TimeoutException("commit failed") }
        );

        // when
        var act = () =>
            runner.ExecuteBatchAsync(
                _rows,
                (_, _) => _Settle(completed: [_rows[0], _rows[1]], failed: [_rows[2]]),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<UncommittedInboxCommitException>();
        _probed!
            .Completed.Select(static fence => fence.StorageId)
            .Should()
            .Equal(_rows[0].StorageId, _rows[1].StorageId);
        _calls.Should().NotContain("drain");
        _rows.Select(static row => row.InboxAttemptFence).Should().Equal(fences);
    }

    #region Helpers

    private Task<InboxBatchSettlement> _Settle(
        IReadOnlyList<MediumMessage> completed,
        IReadOnlyList<MediumMessage> failed
    )
    {
        _calls.Add("handler");
        return Task.FromResult(
            new InboxBatchSettlement(
                completed,
                [
                    .. failed.Select(static row => new ReceiveRetryStateChange
                    {
                        Message = row,
                        State = StatusName.Scheduled,
                        KeepLease = true,
                        OriginalRetries = row.Retries,
                        OriginalInlineAttempts = row.InlineAttempts,
                    }),
                ]
            )
        );
    }

    private void _CompleteReturns(Func<Guid, bool> applied)
    {
        _storage
            .CompleteReceivedInboxesAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                _transaction,
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                _calls.Add("complete");
                return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>([
                    .. call.Arg<IReadOnlyList<MediumMessage>>()
                        .Select(row =>
                            applied(row.StorageId)
                                ? _Applied(row.StorageId)
                                : new ReceivedRowResult
                                {
                                    StorageId = row.StorageId,
                                    Outcome = ReceivedRowOutcome.Stale,
                                }
                        ),
                ]);
            });
    }

    private static ReceivedRowResult _Applied(Guid storageId) =>
        new() { StorageId = storageId, Outcome = ReceivedRowOutcome.Applied };

    private ValueTask _Record(string call)
    {
        _calls.Add(call);
        return ValueTask.CompletedTask;
    }

    private static MediumMessage _CreateRow()
    {
        var storageId = Guid.NewGuid();
        return new MediumMessage
        {
            StorageId = storageId,
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = "test.batch",
                },
                "{}"
            ),
            Content = "{}",
            Lane = MessageLane.Queue,
            Added = DateTimeOffset.UnixEpoch,
            Lease = new RowLeaseSnapshot(7, RowLeaseState.Active, ExpiresAt: null, Holder: "host", TakeoverCount: 0),
            InboxAttemptFence = new InboxAttemptFence(
                storageId,
                MessageLane.Queue,
                Generation: 1,
                Guid.NewGuid(),
                Guid.NewGuid(),
                LeaseGeneration: 7
            ),
        };
    }

    private sealed class FakeAttempt(InboxTransactionRunnerBatchTests test) : InboxAttemptTransaction
    {
        public Exception? CommitFault { get; init; }

        public override IUnitOfWork UnitOfWork => test._unitOfWork;

        public override DbTransaction Transaction => test._transaction;

        public override ValueTask FlushAsync(CancellationToken cancellationToken) => test._Record("flush");

        public override Task CommitAsync(CancellationToken cancellationToken)
        {
            test._calls.Add("commit");
            return CommitFault is null ? Task.CompletedTask : Task.FromException(CommitFault);
        }

        public override Task RollbackAsync(CancellationToken cancellationToken)
        {
            test._calls.Add("rollback");
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync() => test._Record("dispose");
    }

    private sealed class TestRunner(InboxTransactionRunnerBatchTests test, FakeAttempt attempt)
        : InboxTransactionRunner(test._resolver, test._storage, NullLogger.Instance)
    {
        protected override ValueTask<InboxAttemptTransaction> BeginAttemptAsync(CancellationToken cancellationToken)
        {
            test._calls.Add("begin");
            return ValueTask.FromResult<InboxAttemptTransaction>(attempt);
        }
    }

    #endregion
}
#pragma warning restore CA2000
