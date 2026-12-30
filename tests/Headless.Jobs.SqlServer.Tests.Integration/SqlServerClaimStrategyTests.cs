// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerClaimStrategyTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task sql_server_cron_materialization_and_workflow_locks_acquire_no_range_locks()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sqlserver-no-holdlock",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var provider = host.Persistence;
        var cronId = Guid.NewGuid();
        var definition = new CronJobEntity
        {
            Id = cronId,
            Function = "range.check.cron",
            ContractVersion = "1",
            Expression = "* * * * *",
        };
        await provider.InsertCronJobsAsync([definition], ct);

        var workflowId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = workflowId,
            Function = "range.check.wf",
            ScheduledAt = FixedInstants.LongPast,
            WorkflowId = workflowId,
        };
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 1, 0, 0, TimeSpan.Zero),
            WorkflowId = workflowId,
        };

        await provider.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = workflowId,
                Name = "range-check-wf",
                RootFunction = root.Function,
                Status = JobWorkflowStatus.Running,
            },
            root,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            ct
        );

        var holdlockCommands = new ConcurrentQueue<string>();
        var rangeLocksObserved = new ConcurrentQueue<string>();
        using var probe = new SqlClientHoldlockProbe(fixture.ConnectionString, holdlockCommands, rangeLocksObserved);

        var scheduledAt = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var dispatch = new JobManagerDispatchContext(cronId)
        {
            FunctionName = definition.Function,
            Expression = definition.Expression,
            ScheduleRevision = definition.ScheduleRevision,
            OnNodeDeath = NodeDeathPolicy.Retry,
        };
        var claimed = await provider.QueueCronJobOccurrencesAsync((scheduledAt, [dispatch]), ct).ToArrayAsync(ct);
        claimed.Should().ContainSingle();

        _ = await provider.CancelWorkflowAsync(workflowId, null, rejectCrossTenant: false, ct);

        probe.Inspections.Should().BePositive("a probe that saw no statement proves nothing");
        holdlockCommands.Should().BeEmpty("SQL Server cron claim and workflow locks must not use HOLDLOCK range locks");
        rangeLocksObserved
            .Should()
            .BeEmpty("SQL Server lock manager must hold no Range% locks during these transactions");
    }

    // Reads the lock manager right after each statement, while the store's transaction still holds what it took.
    private sealed class SqlClientHoldlockProbe
        : IObserver<DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>,
            IDisposable
    {
        private readonly AsyncLocal<bool> _armed = new();
        private readonly string _connectionString;
        private readonly ConcurrentQueue<string> _holdlockCommands;
        private readonly ConcurrentQueue<string> _rangeLocks;
        private readonly IDisposable _listeners;
        private IDisposable? _sqlClient;
        private int _inspections;

        public SqlClientHoldlockProbe(
            string connectionString,
            ConcurrentQueue<string> holdlockCommands,
            ConcurrentQueue<string> rangeLocks
        )
        {
            _connectionString = connectionString;
            _holdlockCommands = holdlockCommands;
            _rangeLocks = rangeLocks;
            _armed.Value = true;
            _listeners = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public int Inspections => Volatile.Read(ref _inspections);

        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
            {
                _sqlClient = value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (!_armed.Value || value.Value is not IReadOnlyList<KeyValuePair<string, object>> payload)
            {
                return;
            }

            var command = payload.Select(static p => p.Value).OfType<SqlCommand>().FirstOrDefault();

            if (
                command?.CommandText is not { } sql
                || sql.Contains("sys.dm_tran_locks", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            if (string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandBefore", StringComparison.Ordinal))
            {
                if (sql.Contains("HOLDLOCK", StringComparison.OrdinalIgnoreCase))
                {
                    _holdlockCommands.Enqueue(sql);
                }
            }
            else if (
                string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandAfter", StringComparison.Ordinal)
                && command.Transaction is not null
                && (
                    sql.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains("CronJobs", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                _Inspect();
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            _sqlClient?.Dispose();
            _listeners.Dispose();
        }

        private void _Inspect()
        {
            Interlocked.Increment(ref _inspections);
            using var inspector = new SqlConnection(_connectionString);
            inspector.Open();
            using var check = new SqlCommand(
                "SELECT request_mode FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND request_mode LIKE 'Range%';",
                inspector
            );
            using var reader = check.ExecuteReader();

            while (reader.Read())
            {
                _rangeLocks.Enqueue(reader.GetString(0));
            }
        }
    }
}
