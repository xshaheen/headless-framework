// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Net.Sockets;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

namespace Tests;

/// <summary>
/// The per-attempt-connection runner behind <c>RunAsync(NpgsqlDataSource, …)</c> and
/// <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqlConnection&gt;&gt;, …)</c>: which replay policy applies, and
/// that each attempt owns, and outlives, nothing but its own connection. The providers' real behavior against a
/// database is pinned by the replay conformance suite.
/// </summary>
public sealed class UnitOfWorkReplayTests : TestBase
{
    private static RetryStrategyOptions _ReplayEverythingOnce() =>
        new()
        {
            MaxRetryAttempts = 1,
            Delay = TimeSpan.Zero,
            ShouldHandle = static args => ValueTask.FromResult(args.Outcome.Exception is not null),
        };

    [Fact]
    public async Task should_not_replay_when_neither_the_host_nor_the_call_configures_a_strategy()
    {
        var run = new Run(new UnitOfWorkFactory());

        var act = () => run.ExecuteAsync(failFirstAttempts: 1, retry: null, AbortToken);

        await act.Should().ThrowAsync<TransientFaultException>();
        run.Attempts.Should().Be(1, "replay is off by default");
    }

    [Fact]
    public async Task should_replay_with_the_host_default_when_the_call_passes_none()
    {
        var run = new Run(
            new UnitOfWorkFactory(retryOptions: new UnitOfWorkRetryOptions { RetryStrategy = _ReplayEverythingOnce() })
        );

        var result = await run.ExecuteAsync(failFirstAttempts: 1, retry: null, AbortToken);

        result.Should().Be(2);
        run.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_prefer_the_calls_strategy_over_the_host_default()
    {
        var run = new Run(
            new UnitOfWorkFactory(retryOptions: new UnitOfWorkRetryOptions { RetryStrategy = _ReplayEverythingOnce() })
        );
        var never = new RetryStrategyOptions
        {
            MaxRetryAttempts = 1,
            Delay = TimeSpan.Zero,
            ShouldHandle = static _ => ValueTask.FromResult(false),
        };

        var act = () => run.ExecuteAsync(failFirstAttempts: 1, retry: never, AbortToken);

        await act.Should().ThrowAsync<TransientFaultException>();
        run.Attempts.Should().Be(1, "the call's own strategy classified the fault as permanent");
    }

    [Fact]
    public async Task should_replay_with_the_calls_strategy_on_a_factory_it_does_not_own()
    {
        // A foreign IUnitOfWorkFactory has no host default to fall back on, but a per-call strategy still applies.
        var foreign = Substitute.For<IUnitOfWorkFactory>();
        var owned = new UnitOfWorkFactory();
        foreign.Enlist(Arg.Any<IUnitOfWorkResource>()).Returns(call => owned.Enlist(call.Arg<IUnitOfWorkResource>()));
        var run = new Run(foreign);

        var result = await run.ExecuteAsync(failFirstAttempts: 1, retry: _ReplayEverythingOnce(), AbortToken);

        result.Should().Be(2);
        run.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_run_each_attempt_on_its_own_connection_and_dispose_it_after_the_unit_is_unwound()
    {
        var run = new Run(new UnitOfWorkFactory());

        await run.ExecuteAsync(failFirstAttempts: 1, retry: _ReplayEverythingOnce(), AbortToken);

        run.Connections.Should().HaveCount(2, "a replay never reuses the connection a failed attempt used");
        run.Connections.Should().OnlyContain(connection => connection.Disposed);
        run.Connections[0]
            .ResourceRollbackCallsWhenDisposed.Should()
            .Be(1, "the failed attempt's transaction is rolled back before its connection goes away");
        run.Connections[1].ResourceCommitCallsWhenDisposed.Should().Be(1);
    }

    [Fact]
    public async Task should_dispose_the_connection_when_the_attempt_is_not_replayed()
    {
        var run = new Run(new UnitOfWorkFactory());

        var act = () => run.ExecuteAsync(failFirstAttempts: 1, retry: null, AbortToken);

        await act.Should().ThrowAsync<TransientFaultException>();
        run.Connections.Should().ContainSingle().Which.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_replay_a_commit_fault_even_when_the_strategy_classifies_it_as_transient()
    {
        var run = new Run(new UnitOfWorkFactory()) { CommitFault = new TransientFaultException() };

        var act = () => run.ExecuteAsync(failFirstAttempts: 0, retry: _ReplayEverythingOnce(), AbortToken);

        await act.Should().ThrowAsync<TransientFaultException>();
        run.Attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_preserve_the_commit_outcome_when_disposing_an_attempt_faults(bool inDoubt)
    {
        var commitFault = inDoubt ? new TimeoutException("Lost commit response.") : null;
        var run = new Run(new UnitOfWorkFactory())
        {
            CommitFault = commitFault,
            DisposeFault = new TransientFaultException(),
        };
        var act = () => run.ExecuteAsync(failFirstAttempts: 0, retry: _ReplayEverythingOnce(), AbortToken);

        if (inDoubt)
        {
            var thrown = await act.Should().ThrowAsync<UnitOfWorkInDoubtException>();
            thrown.Which.InnerException.Should().BeSameAs(commitFault);
        }
        else
        {
            (await act()).Should().Be(1);
        }

        run.Attempts.Should().Be(1);
        run.Connections.Should().ContainSingle().Which.ResourceCommitCallsWhenDisposed.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_an_invalid_strategy_with_pollys_validation()
    {
        var run = new Run(new UnitOfWorkFactory());
        var invalid = new RetryStrategyOptions { MaxRetryAttempts = -1 };

        var act = () => run.ExecuteAsync(failFirstAttempts: 0, retry: invalid, AbortToken);

        await act.Should().ThrowAsync<System.ComponentModel.DataAnnotations.ValidationException>();
        run.Attempts.Should().Be(0);
    }

    [Fact]
    public void should_resolve_the_host_default_from_configured_options()
    {
        var retry = _ReplayEverythingOnce();
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.Configure<UnitOfWorkRetryOptions>(options => options.RetryStrategy = retry);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<UnitOfWorkRetryOptions>>().Value.RetryStrategy.Should().BeSameAs(retry);
        ((UnitOfWorkFactory)provider.GetRequiredService<IUnitOfWorkFactory>())
            .DefaultReplayStrategy.Should()
            .BeOfType<ResiliencePipelineUnitOfWorkExecutionStrategy>();
    }

    [Fact]
    public void should_default_to_no_replay()
    {
        new UnitOfWorkRetryOptions().RetryStrategy.Should().BeNull();
    }

    [Fact]
    public async Task should_handle_a_transient_relational_fault_by_default()
    {
        var transient = new FakeDbException(isTransient: true, inner: new SocketException());

        (await _DefaultShouldHandleAsync(transient, CancellationToken.None)).Should().BeTrue();
        (await _DefaultShouldHandleAsync(new FakeDbException(sqlState: "40001"), CancellationToken.None))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_not_handle_a_permanent_fault_or_a_cancellation_by_default()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await _DefaultShouldHandleAsync(new FakeDbException(sqlState: "23505"), CancellationToken.None))
            .Should()
            .BeFalse();
        (await _DefaultShouldHandleAsync(new InvalidOperationException(), CancellationToken.None)).Should().BeFalse();
        (await _DefaultShouldHandleAsync(new OperationCanceledException(), CancellationToken.None)).Should().BeFalse();
        (await _DefaultShouldHandleAsync(new FakeDbException(isTransient: true), cancelled.Token)).Should().BeFalse();
    }

    [Fact]
    public async Task should_preserve_open_fault_and_replay_when_disposing_failed_attempt_connection_throws()
    {
        var factory = new UnitOfWorkFactory();
        var driver = new DbConnectionUnitOfWorkDriver<FaultingDbConnection>();
        var attempts = 0;

        var result = await driver.RunPerAttemptConnectionAsync(
            factory,
            _ =>
            {
                attempts++;

                return ValueTask.FromResult(
                    new FaultingDbConnection(
                        openFault: attempts == 1 ? new TransientFaultException() : null,
                        disposeFault: attempts == 1 ? new InvalidOperationException("dispose failed") : null
                    )
                );
            },
            (_, _, _) => Task.FromResult(attempts),
            System.Data.IsolationLevel.ReadCommitted,
            new RetryStrategyOptions
            {
                MaxRetryAttempts = 1,
                Delay = TimeSpan.Zero,
                ShouldHandle = static args => ValueTask.FromResult(args.Outcome.Exception is TransientFaultException),
            },
            AbortToken
        );

        result.Should().Be(2);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_preserve_begin_transaction_fault_when_closing_newly_opened_connection_throws()
    {
        var factory = new UnitOfWorkFactory();
        var driver = new DbConnectionUnitOfWorkDriver<FaultingDbConnection>();
        await using var connection = new FaultingDbConnection(
            beginFault: new InvalidOperationException("begin failed"),
            closeFault: new InvalidOperationException("close failed")
        );

        var act = () =>
            driver.BeginAsync(factory, connection, System.Data.IsolationLevel.ReadCommitted, AbortToken).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("begin failed");
    }

    private static async ValueTask<bool> _DefaultShouldHandleAsync(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        var context = ResilienceContextPool.Shared.Get(cancellationToken);

        try
        {
            return await UnitOfWorkRetryOptions.DefaultShouldHandle(
                new RetryPredicateArguments<object>(context, Outcome.FromException<object>(exception), attemptNumber: 0)
            );
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private sealed class TransientFaultException() : Exception("Simulated transient failure.");

    /// <summary>One RunPerAttemptConnectionAsync call over fake connections and fake owned resources.</summary>
    private sealed class Run(IUnitOfWorkFactory factory)
    {
        public List<FakeConnection> Connections { get; } = [];

        public int Attempts { get; private set; }

        public Exception? CommitFault { get; init; }

        public Exception? DisposeFault { get; init; }

        public Task<int> ExecuteAsync(
            int failFirstAttempts,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken
        )
        {
            return UnitOfWorkRunner.RunPerAttemptConnectionAsync(
                factory,
                _ =>
                {
                    var connection = new FakeConnection(
                        new FakeUnitOfWorkResource { CommitFault = CommitFault },
                        DisposeFault
                    );
                    Connections.Add(connection);

                    return ValueTask.FromResult(connection);
                },
                (connection, ct) => ValueTask.FromResult(factory.Enlist(connection.Resource)),
                (_, _, _) =>
                {
                    Attempts++;

                    return Attempts <= failFirstAttempts
                        ? Task.FromException<int>(new TransientFaultException())
                        : Task.FromResult(Attempts);
                },
                retry,
                cancellationToken
            );
        }
    }

    private sealed class FakeConnection(FakeUnitOfWorkResource resource, Exception? disposeFault) : IAsyncDisposable
    {
        public FakeUnitOfWorkResource Resource { get; } = resource;

        public bool Disposed { get; private set; }

        public int ResourceRollbackCallsWhenDisposed { get; private set; }

        public int ResourceCommitCallsWhenDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            ResourceRollbackCallsWhenDisposed = Resource.RollbackCalls;
            ResourceCommitCallsWhenDisposed = Resource.CommitCalls;

            return disposeFault is null ? ValueTask.CompletedTask : ValueTask.FromException(disposeFault);
        }
    }

    private sealed class FakeDbException(string? sqlState = null, bool isTransient = false, Exception? inner = null)
        : DbException("fake database failure", inner)
    {
        public override string? SqlState { get; } = sqlState;

        public override bool IsTransient { get; } = isTransient;
    }

    private sealed class FaultingDbConnection(
        Exception? openFault = null,
        Exception? beginFault = null,
        Exception? closeFault = null,
        Exception? disposeFault = null
    ) : DbConnection
    {
        private System.Data.ConnectionState _state = System.Data.ConnectionState.Closed;

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "test";

        public override string DataSource => "localhost";

        public override string ServerVersion => "0";

        public override System.Data.ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close()
        {
            if (closeFault is not null)
            {
                throw closeFault;
            }

            _state = System.Data.ConnectionState.Closed;
        }

        public override Task CloseAsync()
        {
            if (closeFault is not null)
            {
                return Task.FromException(closeFault);
            }

            _state = System.Data.ConnectionState.Closed;
            return Task.CompletedTask;
        }

        public override void Open()
        {
            if (openFault is not null)
            {
                throw openFault;
            }

            _state = System.Data.ConnectionState.Open;
        }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            if (openFault is not null)
            {
                return Task.FromException(openFault);
            }

            _state = System.Data.ConnectionState.Open;
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            if (disposeFault is not null)
            {
                return ValueTask.FromException(disposeFault);
            }

            return base.DisposeAsync();
        }

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
        {
            if (beginFault is not null)
            {
                throw beginFault;
            }

            return Substitute.For<DbTransaction>();
        }

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
