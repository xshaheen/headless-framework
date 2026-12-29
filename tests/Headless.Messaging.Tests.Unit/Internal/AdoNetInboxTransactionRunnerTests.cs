// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Internal;

/// <summary>
/// The raw ADO.NET inbox runner owns the connection and transaction of every attempt, so a fault anywhere in the
/// attempt must still return the pooled connection.
/// </summary>
public sealed class AdoNetInboxTransactionRunnerTests : TestBase
{
    private readonly ITransactionalInboxStorage _storage = Substitute.For<ITransactionalInboxStorage>();
    private readonly IDeliveryCoordinationResolver _resolver = Substitute.For<IDeliveryCoordinationResolver>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private readonly MediumMessage _message = new()
    {
        StorageId = Guid.NewGuid(),
        Origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString(),
                [Headers.MessageName] = "test.messageName",
            },
            "{}"
        ),
        Content = "{}",
        Lane = MessageLane.Bus,
        Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public async Task should_dispose_the_connection_when_opening_it_fails()
    {
        // given
        await using var connection = new FakeConnection { OpenFault = new InvalidOperationException("open failed") };
        var handlerEntered = false;
        var runner = _CreateRunner(connection, (_, _) => _unitOfWork);

        // when
        var act = () =>
            runner.ExecuteAsync(
                _message,
                (_, _) =>
                {
                    handlerEntered = true;
                    return Task.CompletedTask;
                },
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<InboxAttemptNotStartedException>())
            .WithInnerException<InvalidOperationException>()
            .WithMessage("open failed");
        connection.WasDisposed.Should().BeTrue();
        handlerEntered.Should().BeFalse();
    }

    [Fact]
    public async Task should_dispose_the_transaction_and_connection_when_enlisting_fails()
    {
        // given
        await using var connection = new FakeConnection();
        var runner = _CreateRunner(connection, (_, _) => throw new InvalidOperationException("already bound"));

        // when
        var act = () => runner.ExecuteAsync(_message, (_, _) => Task.CompletedTask, AbortToken);

        // then
        (await act.Should().ThrowAsync<InboxAttemptNotStartedException>())
            .WithInnerException<InvalidOperationException>()
            .WithMessage("already bound");
        connection.Transaction!.WasDisposed.Should().BeTrue();
        connection.WasDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_dispose_the_transaction_and_connection_when_disposing_the_unit_fails()
    {
        // given: a committed attempt whose unit faults while being disposed
        await using var connection = new FakeConnection();
        _unitOfWork.DisposeAsync().Returns(_ => throw new InvalidOperationException("unit dispose failed"));
        _storage
            .CompleteReceivedInboxAsync(_message, Arg.Any<DbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var runner = _CreateRunner(connection, (_, _) => _unitOfWork);

        // when
        var act = () => runner.ExecuteAsync(_message, (_, _) => Task.CompletedTask, AbortToken);

        // then: the fault surfaces after entry, and neither resource leaks
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("unit dispose failed");
        connection.Transaction!.Committed.Should().BeTrue();
        connection.Transaction.WasDisposed.Should().BeTrue();
        connection.WasDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_mark_only_the_handler_as_a_raw_inbox_attempt(bool batch)
    {
        // given: after-commit work runs once the row is durable, so it may commit on its own
        await using var connection = new FakeConnection();
        _CompleteEveryRow();
        bool? afterCommit = null;
        _unitOfWork
            .CompleteAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                afterCommit = RawInboxAttempt.IsRunning;

                return ValueTask.CompletedTask;
            });
        var runner = _CreateRunner(connection, (_, _) => _unitOfWork);
        bool? inHandler = null;

        // when
        await _RunAsync(runner, batch, async () =>
        {
            await Task.Yield();
            inHandler = RawInboxAttempt.IsRunning;
        });

        // then
        inHandler.Should().BeTrue();
        afterCommit.Should().BeFalse();
        RawInboxAttempt.IsRunning.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_unmark_a_background_task_when_the_attempt_faults(bool batch)
    {
        // given: the handler leaves a task running and then throws
        await using var connection = new FakeConnection();
        var runner = _CreateRunner(connection, (_, _) => _unitOfWork);
        var attemptEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? background = null;

        // when
        var act = () => _RunAsync(runner, batch, () =>
            {
                background = readAfterTheAttemptAsync();

                throw new InvalidOperationException("handler");
            });

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler");
        attemptEnded.SetResult();
        (await background!.Bounded()).Should().BeFalse();
        RawInboxAttempt.IsRunning.Should().BeFalse();

        async Task<bool> readAfterTheAttemptAsync()
        {
            await attemptEnded.Task;

            return RawInboxAttempt.IsRunning;
        }
    }

    [Fact]
    public async Task should_roll_back_transaction_before_draining_on_failed_on_pre_commit_fault()
    {
        // given: a real observed-mode unit enlisted over the ADO.NET transaction
        await using var connection = new FakeConnection();
        var unitOfWorkFactory = new UnitOfWorkFactory(NullLogger<UnitOfWorkFactory>.Instance);
        var runner = new AdoNetInboxTransactionRunner(
            () => connection,
            (conn, tx) => unitOfWorkFactory.Enlist(new ObservedAdoResource(conn, tx)),
            _resolver,
            _storage,
            NullLogger.Instance
        );
        _resolver
            .Resolve(Arg.Any<IUnitOfWork>())
            .Returns(call => DeliveryCoordination.Compatible(call.Arg<IUnitOfWork>(), connection.Transaction));

        UnitOfWorkFailureReason? observedReason = null;
        bool? transactionRolledBackDuringCallback = null;

        // when
        var act = () =>
            runner.ExecuteAsync(
                _message,
                (unitOfWork, _) =>
                {
                    unitOfWork.OnFailed(failure =>
                    {
                        observedReason = failure.Reason;
                        transactionRolledBackDuringCallback = connection.Transaction!.RolledBack;
                        return ValueTask.CompletedTask;
                    });
                    throw new InvalidOperationException("handler boom");
                },
                AbortToken
            );

        // then: OnFailed runs after the database transaction rolled back and observes RolledBack, not Abandoned
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler boom");
        observedReason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        transactionRolledBackDuringCallback.Should().BeTrue();
        connection.Transaction!.WasDisposed.Should().BeTrue();
        connection.WasDisposed.Should().BeTrue();
    }

    private sealed class ObservedAdoResource(DbConnection connection, DbTransaction transaction)
        : IRelationalUnitOfWorkResource
    {
        public bool IsOwned => false;

        public DbConnection Connection => connection;

        public DbTransaction Transaction => transaction;

        public bool IsTransactionCompleted => false;

        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private Task _RunAsync(AdoNetInboxTransactionRunner runner, bool batch, Func<Task> handler)
    {
        return batch
            ? runner.ExecuteBatchAsync(
                [_message],
                async (_, _) =>
                {
                    await handler();

                    return new InboxBatchSettlement([_message], []);
                },
                AbortToken
            )
            : runner.ExecuteAsync(_message, (_, _) => handler(), AbortToken);
    }

    private void _CompleteEveryRow()
    {
        _storage
            .CompleteReceivedInboxAsync(_message, Arg.Any<DbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        _storage
            .CompleteReceivedInboxesAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<DbTransaction>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>([
                    new() { StorageId = _message.StorageId, Outcome = ReceivedRowOutcome.Applied },
                ])
            );
    }

    private AdoNetInboxTransactionRunner _CreateRunner(
        FakeConnection connection,
        Func<DbConnection, DbTransaction, IUnitOfWork> enlist
    )
    {
        _resolver
            .Resolve(_unitOfWork)
            .Returns(_ => DeliveryCoordination.Compatible(_unitOfWork, connection.Transaction));

        return new AdoNetInboxTransactionRunner(() => connection, enlist, _resolver, _storage, NullLogger.Instance);
    }

    private sealed class FakeConnection : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        public Exception? OpenFault { get; init; }

        public FakeTransaction? Transaction { get; private set; }

        public bool WasDisposed { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "test";

        public override string DataSource => "test";

        public override string ServerVersion => "1";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open()
        {
            if (OpenFault is not null)
            {
                throw OpenFault;
            }

            _state = ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            Transaction = new FakeTransaction(this, isolationLevel);
            return Transaction;
        }

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FakeTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public bool Committed { get; private set; }

        public bool RolledBack { get; private set; }

        public bool WasDisposed { get; private set; }

        public override IsolationLevel IsolationLevel => isolationLevel;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => Committed = true;

        public override void Rollback() => RolledBack = true;

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}
