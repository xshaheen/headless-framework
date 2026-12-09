// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Native claim scopes retry a transient fault raised before their commit as a whole, in a fresh transaction, on every
/// engine, and never retry a fault raised by the commit. Each provider supplies the exception its driver raises for a
/// deadlock victim.
/// </summary>
public abstract class JobsClaimRetryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _ClaimRetryEventName = "JobsClaimTransientRetry";

    /// <summary>Creates the exception the provider's driver raises when the database picks a deadlock victim.</summary>
    protected abstract Exception CreateTransientClaimFailure();

    /// <summary>Returns whether <paramref name="exception" /> is the failure <see cref="CreateTransientClaimFailure" /> made.</summary>
    protected abstract bool IsInjectedFailure(Exception exception);

    [Fact]
    public virtual Task transient_fault_before_commit_is_retried_and_commits_correct_durable_state() =>
        _WithArmedRetryScenarioAsync(
            "deadlock-retry-a",
            "deadlock-retry",
            ClaimFaultPoint.Begin,
            failuresToInject: 1,
            async (persistence, jobId, fault, logs, ct) =>
            {
                var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

                // The retry path really ran: the first scope failed, the second committed.
                fault.InjectedFailureCount.Should().Be(1);
                fault.AttemptCount.Should().Be(2);
                _CountClaimRetries(logs).Should().Be(1);
                claimed.Should().ContainSingle().Which.Id.Should().Be(jobId);
                claimed[0].Lease.Holder.Should().NotBeNullOrWhiteSpace();
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(jobId, ct);
                status.Should().Be((int)JobStatus.Queued);
                JobsCoordinationFixtureExtensions.ActiveHolder(lease).Should().Be(claimed[0].Lease.Holder);
                lease.ExpiresAt.Should().NotBeNull();
            },
            AbortToken
        );

    [Fact]
    public virtual Task transient_retries_are_bounded_and_the_driver_exception_propagates() =>
        // One initial attempt plus the strategy's two retries — the budget is bounded, not infinite.
        _AssertFailedClaimRolledBackAsync(
            "deadlock-retry-b",
            "deadlock-exhausted",
            ClaimFaultPoint.Begin,
            expectedFailures: 3,
            expectedRetries: 2,
            AbortToken
        );

    [Fact]
    public virtual Task transient_fault_from_the_commit_is_not_retried_and_the_driver_exception_propagates() =>
        // A commit fault may come from a claim the database already made durable, so it is never retried, even
        // when the driver calls it transient.
        _AssertFailedClaimRolledBackAsync(
            "commit-fault",
            "commit-fault",
            ClaimFaultPoint.Commit,
            expectedFailures: 1,
            expectedRetries: 0,
            AbortToken
        );

    private Task _AssertFailedClaimRolledBackAsync(
        string nodeId,
        string function,
        ClaimFaultPoint point,
        int expectedFailures,
        int expectedRetries,
        CancellationToken ct
    ) =>
        _WithArmedRetryScenarioAsync(
            nodeId,
            function,
            point,
            failuresToInject: int.MaxValue,
            async (persistence, jobId, fault, logs, innerCt) =>
            {
                var claim = async () => await persistence.QueueTimedOutTimeJobsAsync(innerCt).ToArrayAsync(innerCt);

                IsInjectedFailure((await claim.Should().ThrowAsync<Exception>()).Which).Should().BeTrue();
                fault.InjectedFailureCount.Should().Be(expectedFailures);
                _CountClaimRetries(logs).Should().Be(expectedRetries);
                // The claim rolled back, so the row was never leased.
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(jobId, innerCt);
                status.Should().Be((int)JobStatus.Idle);
                lease.Should().Be(default(RowLeaseSnapshot));
            },
            ct
        );

    private async Task _WithArmedRetryScenarioAsync(
        string nodeId,
        string function,
        ClaimFaultPoint point,
        int failuresToInject,
        Func<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            Guid,
            ClaimFaultInterceptor,
            RecordingLoggerProvider,
            CancellationToken,
            Task
        > verify,
        CancellationToken ct
    )
    {
        var fault = new ClaimFaultInterceptor(point, failuresToInject, CreateTransientClaimFailure);
        using var logs = new RecordingLoggerProvider();
        // The claim yields nothing, and never opens the transaction the fault fails, until the node holds a
        // stamp owner, which waitForStampOwner guarantees before Arm().
        await using var host = await fixture.StartHostAsync(
            nodeId,
            waitForStampOwner: true,
            useNativeClaims: true,
            interceptor: fault,
            configureServices: services => services.AddLogging(logging => logging.AddProvider(logs)),
            cancellationToken: ct
        );
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            ExecutionTime = DateTime.UtcNow.AddMinutes(-1),
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);
        fault.Arm();

        await verify(host.Persistence, job.Id, fault, logs, ct);
    }

    private static int _CountClaimRetries(RecordingLoggerProvider logs) =>
        logs.Entries.Count(entry => string.Equals(entry.EventId.Name, _ClaimRetryEventName, StringComparison.Ordinal));
}

/// <summary>Where <see cref="ClaimFaultInterceptor" /> fails the claim scope.</summary>
public enum ClaimFaultPoint
{
    /// <summary>The claim transaction's begin: before the commit, so the scope is retried.</summary>
    Begin = 0,

    /// <summary>The claim transaction's commit: the scope is never retried.</summary>
    Commit = 1,
}

/// <summary>
/// Fails the claim scope with the provider's own transient exception, at the EF transaction begin or commit rather
/// than in a <c>DbCommandInterceptor</c>, because the native claim statements are raw ADO commands built off the
/// underlying connection and never reach EF's command interception pipeline. The begin and the commit are the first
/// and last EF-observable steps inside the retried scope, so a failure at the begin discards the attempt the way a
/// fault in its statements does.
/// </summary>
public sealed class ClaimFaultInterceptor(ClaimFaultPoint point, int failuresToInject, Func<Exception> createFailure)
    : DbCommandInterceptor,
        IDbTransactionInterceptor
{
    // Transactions that carried an EF-issued command. The native claim scope issues none — it builds raw ADO
    // commands off the underlying connection — so this is what separates a claim commit from an unrelated EF
    // write (the dead-owner reclaimer's ExecuteUpdate, seeding, coordination bookkeeping) sharing the host. Npgsql
    // reuses one transaction object per pooled connection, so the mark is cleared whenever a transaction starts.
    private readonly ConcurrentDictionary<DbTransaction, byte> _efTouchedTransactions = new();
    private int _armed;
    private int _attempts;
    private int _injectedFailures;

    /// <summary>
    /// Claim-scope begins or commits (per <see cref="ClaimFaultPoint" />) observed after <see cref="Arm" />,
    /// including the ones that were failed.
    /// </summary>
    public int AttemptCount => Volatile.Read(ref _attempts);

    /// <summary>Injected failures actually thrown — proves the retry path was exercised, not skipped.</summary>
    public int InjectedFailureCount => Volatile.Read(ref _injectedFailures);

    /// <summary>Starts faulting; called after seeding so setup writes commit normally.</summary>
    public void Arm() => Interlocked.Exchange(ref _armed, 1);

    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default
    )
    {
        // Only the claim scope begins an EF transaction once the test arms the interceptor: the other EF work the
        // host runs is single-statement and implicit-transaction.
        if (point == ClaimFaultPoint.Begin)
        {
            _InjectIfArmed();
        }

        return ValueTask.FromResult(result);
    }

    public DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result
    )
    {
        _efTouchedTransactions.TryRemove(result, out _);

        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        _efTouchedTransactions.TryRemove(result, out _);

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        if (point == ClaimFaultPoint.Commit && !_efTouchedTransactions.ContainsKey(transaction))
        {
            _InjectIfArmed();
        }

        return ValueTask.FromResult(result);
    }

    private void _InjectIfArmed()
    {
        if (Volatile.Read(ref _armed) == 1 && Interlocked.Increment(ref _attempts) <= failuresToInject)
        {
            Interlocked.Increment(ref _injectedFailures);

            throw createFailure();
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _TrackTransaction(command);

        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _TrackTransaction(command);

        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _TrackTransaction(command);

        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void _TrackTransaction(DbCommand command)
    {
        if (command.Transaction is { } transaction)
        {
            _efTouchedTransactions.TryAdd(transaction, 0);
        }
    }
}
