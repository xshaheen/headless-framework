// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// An immediate claim of more rows than one grant statement takes commits statement by statement. A cancel or a store
/// fault partway through must return the rows already granted, so none is left under a lease that nobody runs.
/// </summary>
public abstract class JobsImmediateClaimConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    // Three statements, so one is still unsent when the statement under way at the cancel has been kept.
    private const int _Rows = (2 * JobsLeaseGrant.MaxVersionTokensPerStatement) + 1;

    protected TFixture Fixture => fixture;

    /// <summary>
    /// DDL that makes the store refuse any later write of an <c>InProgress</c> row to <paramref name="table"/>, leaving
    /// the rows already there alone.
    /// </summary>
    protected abstract string RejectNewClaimsSql(string table);

    /// <summary>
    /// Kills the claim's connection between its first grant statement and the effect of its second, while a connection
    /// opened afterwards works. <paramref name="nextGrant"/> is the second statement where the driver exposes it.
    /// </summary>
    protected abstract Task DropClaimConnectionAsync(IDbCommand? nextGrant, CancellationToken cancellationToken);

    protected Task ExecuteSqlAsync(string sql, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(sql, cancellationToken);

    [Fact]
    public virtual async Task cancel_between_grant_statements_returns_every_claimed_time_job()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-cancel-time",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var ids = await _SeedTimeJobsAsync(host, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var probe = new BetweenGrantsProbe(cts.Cancel);

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync(ids, cts.Token);

        probe.AssertFired();
        acquired.Length.Should().BeInRange(JobsLeaseGrant.MaxVersionTokensPerStatement, _Rows - 1);
        await _AssertTimeJobsClaimedExactlyAsync(host, acquired, ct);
    }

    [Fact]
    public virtual async Task failed_grant_statement_keeps_the_time_jobs_claimed_before_it()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-fault-time",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var ids = await _SeedTimeJobsAsync(host, ct);
        using var probe = new BetweenGrantsProbe(
            _RunNow(() => _RejectNewClaimsAsync(fixture.QualifiedTimeJobsTable, ct), ct)
        );

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync(ids, ct);

        probe.AssertFired();
        acquired.Should().HaveCount(JobsLeaseGrant.MaxVersionTokensPerStatement);
        await _AssertTimeJobsClaimedExactlyAsync(host, acquired, ct);
    }

    [Fact]
    public virtual async Task dropped_connection_between_grant_statements_keeps_the_claimed_chains()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-drop-chain",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        TimeJobEntity[] roots =
        [
            .. Enumerable
                .Range(0, _Rows)
                .Select(_ => new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "immediate-claim",
                    Children = [new TimeJobEntity { Id = Guid.NewGuid(), Function = "immediate-claim-child" }],
                }),
        ];
        await host.Persistence.AddTimeJobsAsync(roots, ct);
        using var probe = new BetweenGrantsProbe(command => _RunNow(() => DropClaimConnectionAsync(command, ct), ct)());

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([.. roots.Select(x => x.Id)], ct);

        probe.AssertFired();
        // Fewer than all proves the drop reached the claim; the chains prove the later steps got a new connection.
        acquired.Should().HaveCount(JobsLeaseGrant.MaxVersionTokensPerStatement);
        acquired
            .Should()
            .OnlyContain(x =>
                x.Lease.Holder == host.OwnerTag
                && x.Children.Count == 1
                && x.Children.First().Lease.Holder == host.OwnerTag
            );
    }

    [Fact]
    public virtual async Task failed_first_grant_statement_throws_and_claims_nothing()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-fault-first",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var ids = await _SeedTimeJobsAsync(host, ct);
        await fixture.ExecuteSqlAsync(RejectNewClaimsSql(fixture.QualifiedTimeJobsTable), ct);

        var act = () => host.Persistence.AcquireImmediateTimeJobsAsync(ids, ct);

        await act.Should().ThrowAsync<DbException>();
        var counts = await host.Persistence.GetTimeJobStatusCountsAsync(ct);
        counts.Should().BeEquivalentTo([(JobStatus.Idle, _Rows)]);
    }

    [Fact]
    public virtual async Task cancel_between_grant_statements_returns_every_claimed_cron_occurrence()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-cancel-cron",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var ids = await _SeedCronOccurrencesAsync("claim-cancel-cron", ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var probe = new BetweenGrantsProbe(cts.Cancel);

        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync(ids, cts.Token);

        probe.AssertFired();
        acquired.Length.Should().BeInRange(JobsLeaseGrant.MaxVersionTokensPerStatement, _Rows - 1);
        acquired.Should().OnlyContain(x => x.Status == JobStatus.InProgress && x.Lease.Holder == host.OwnerTag);
        var counts = await host.Persistence.GetCronOccurrenceStatusCountsAsync(ct);
        counts
            .Should()
            .BeEquivalentTo([(JobStatus.InProgress, acquired.Length), (JobStatus.Idle, _Rows - acquired.Length)]);
    }

    [Fact]
    public virtual async Task failed_grant_statement_keeps_the_cron_occurrences_claimed_before_it()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-fault-cron",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var ids = await _SeedCronOccurrencesAsync("claim-fault-cron", ct);
        using var probe = new BetweenGrantsProbe(
            _RunNow(() => _RejectNewClaimsAsync(fixture.QualifiedCronJobOccurrencesTable, ct), ct)
        );

        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync(ids, ct);

        probe.AssertFired();
        acquired.Should().HaveCount(JobsLeaseGrant.MaxVersionTokensPerStatement);
        acquired.Should().OnlyContain(x => x.Status == JobStatus.InProgress && x.Lease.Holder == host.OwnerTag);
        var counts = await host.Persistence.GetCronOccurrenceStatusCountsAsync(ct);
        counts
            .Should()
            .BeEquivalentTo([(JobStatus.InProgress, acquired.Length), (JobStatus.Idle, _Rows - acquired.Length)]);
    }

    private async Task<Guid[]> _SeedCronOccurrencesAsync(string name, CancellationToken cancellationToken)
    {
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, name, "* * * * *", NodeDeathPolicy.Retry, cancellationToken);
        var ids = new Guid[_Rows];

        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = Guid.NewGuid();
            await fixture.SeedCronOccurrenceAsync(
                ids[i],
                cronId,
                (int)JobStatus.Idle,
                ownerId: null,
                NodeDeathPolicy.Retry,
                lockedUntil: null,
                FixedInstants.LongPast.AddSeconds(i),
                cancellationToken
            );
        }

        return ids;
    }

    // The probe's callback is synchronous, and the claim must not send its next statement before the SQL has run.
    private static Action _RunNow(Func<Task> work, CancellationToken cancellationToken) =>
#pragma warning disable VSTHRD002, MA0045 // Blocking is the point: the driver calls back synchronously.
        () => Task.Run(work, cancellationToken).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, MA0045

    private Task _RejectNewClaimsAsync(string table, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(RejectNewClaimsSql(table), cancellationToken);

    private static async Task<Guid[]> _SeedTimeJobsAsync(StartedJobsHost host, CancellationToken cancellationToken)
    {
        TimeJobEntity[] jobs =
        [
            .. Enumerable
                .Range(0, _Rows)
                .Select(_ => new TimeJobEntity { Id = Guid.NewGuid(), Function = "immediate-claim" }),
        ];
        await host.Persistence.AddTimeJobsAsync(jobs, cancellationToken);

        return [.. jobs.Select(x => x.Id)];
    }

    // Every returned row is leased to this node, and the store holds exactly as many InProgress rows, so no claimed row
    // was lost on the way back. The returned time job carries no Status, so only the store can tell it.
    private static async Task _AssertTimeJobsClaimedExactlyAsync(
        StartedJobsHost host,
        TimeJobEntity[] acquired,
        CancellationToken cancellationToken
    )
    {
        acquired.Should().OnlyContain(x => x.Lease.Holder == host.OwnerTag);
        acquired.Should().OnlyHaveUniqueItems(x => x.Id);
        var counts = await host.Persistence.GetTimeJobStatusCountsAsync(cancellationToken);
        counts
            .Should()
            .BeEquivalentTo([(JobStatus.InProgress, acquired.Length), (JobStatus.Idle, _Rows - acquired.Length)]);
    }

    /// <summary>
    /// Runs an action once, in the arming test's own async flow, after its first grant statement committed and before
    /// its second one runs. Claims run raw commands, past EF's interceptors, so it listens to what the drivers publish:
    /// Npgsql ends its activity when a statement's reader is done, and SqlClient announces the next statement.
    /// </summary>
    private sealed class BetweenGrantsProbe
        : IObserver<DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>,
            IDisposable
    {
        private readonly AsyncLocal<bool> _armed = new();
        private readonly Action<IDbCommand?> _action;
        private readonly ActivityListener _npgsql;
        private readonly IDisposable _listeners;
        private IDisposable? _sqlClient;
        private int _sqlClientGrants;
        private int _fired;
        private ExceptionDispatchInfo? _failure;

        public BetweenGrantsProbe(Action action)
            : this(_ => action()) { }

        public BetweenGrantsProbe(Action<IDbCommand?> action)
        {
            _action = action;
            _armed.Value = true;
            _npgsql = new ActivityListener
            {
                ShouldListenTo = static source => string.Equals(source.Name, "Npgsql", StringComparison.Ordinal),
                Sample = static (ref _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (_IsGrant(activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")))
                    {
                        _RunOnce(nextGrant: null);
                    }
                },
            };
            ActivitySource.AddActivityListener(_npgsql);
            _listeners = DiagnosticListener.AllListeners.Subscribe(this);
        }

        /// <summary>
        /// Fails when the action never ran or threw, so a passing test cannot come from a probe that saw nothing or from
        /// a broken setup.
        /// </summary>
        public void AssertFired()
        {
            Volatile.Read(ref _failure)?.Throw();
            Volatile.Read(ref _fired).Should().Be(1);
        }

        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
            {
                _sqlClient = value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (
                !string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandBefore", StringComparison.Ordinal)
                || value.Value is not IReadOnlyList<KeyValuePair<string, object>> payload
            )
            {
                return;
            }

            var command = payload.Select(static p => p.Value).OfType<IDbCommand>().FirstOrDefault();

            if (_IsGrant(command?.CommandText) && ++_sqlClientGrants == 2)
            {
                _RunOnce(command);
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            _sqlClient?.Dispose();
            _listeners.Dispose();
            _npgsql.Dispose();
        }

        // The grant is the only UPDATE of a claim that returns its rows.
        private bool _IsGrant(object? commandText) =>
            _armed.Value
            && commandText is string sql
            && sql.Contains("UPDATE ", StringComparison.Ordinal)
            && (
                sql.Contains("RETURNING", StringComparison.Ordinal)
                || sql.Contains("OUTPUT inserted.", StringComparison.Ordinal)
            );

        private void _RunOnce(IDbCommand? nextGrant)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                try
                {
                    _action(nextGrant);
                }
                catch (Exception exception)
                {
                    // The driver calls back inside the grant, and the claim under test absorbs a fault raised there.
                    Volatile.Write(ref _failure, ExceptionDispatchInfo.Capture(exception));
                }
            }
        }
    }
}
