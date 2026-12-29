// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Xml.Linq;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>
/// The reconcile of a finished parent's timed children, run by many parents at once with read committed snapshot
/// isolation off, where a read waits for every row and index entry another completion has written.
/// </summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerParentReconcileTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    private static readonly XNamespace _ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    [Fact]
    public async Task reconcile_reads_seek_time_jobs_one_key_at_a_time()
    {
        var ct = AbortToken;
        var capture = new _ChildReadCapture();
        // Rebuilt tables, so each plan is compiled for a small table and not reused from a test that filled it.
        await fixture.ResetDatabaseAsync(ct);
        await using var host = await fixture.StartHostAsync(
            "reconcile-plans",
            start: false,
            interceptor: capture,
            cancellationToken: ct
        );
        // The settled wait step sends the reconcile on to look for the children that wait released.
        var parents = await _SeedFinishedParentsAsync(host, count: 2, ct, withSettledWait: true);

        foreach (var (parentId, expectedReads) in new (Guid?, int)[] { (parents[0], 6), (null, 5) })
        {
            capture.Commands.Clear();

            // A forced seek SQL Server cannot honor fails the statement with error 8622, so this call also proves that
            // every hint compiles.
            await host.Persistence.ApplyParentTerminalRunConditionsAsync(parentId, ct);

            var reads = capture.Commands.ToArray();
            // The all-parents pass starts by searching every parent's children, which has no parent to seek by.
            var seekOnly = parentId is null ? reads[2..] : reads;
            foreach (var read in seekOnly)
            {
                var plan = await _ReadCachedPlanAsync(read, ct);
                plan.Should().NotBeNullOrWhiteSpace("every read must leave a cached plan: {0}", read);
                _ScannedTimeJobsIndexes(plan!)
                    .Should()
                    .BeEmpty("parent {0} must not scan TimeJobs; statement:\n{1}\nplan:\n{2}", parentId, read, plan);
                _UnboundedTimeJobsSeeks(plan!)
                    .Should()
                    .BeEmpty("parent {0} must seek TimeJobs by key; statement:\n{1}\nplan:\n{2}", parentId, read, plan);
            }

            // A search the capture stopped seeing would otherwise go unchecked.
            reads.Should().HaveCount(expectedReads, "parent {0}", parentId);
        }
    }

    [Fact]
    public async Task parents_finishing_at_once_do_not_deadlock()
    {
        const int rounds = 5;
        const int parentsPerRound = 32;
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("reconcile-deadlock", start: false, cancellationToken: ct);
        (await _ReadSnapshotReadsAsync(ct)).Should().BeFalse("the deadlock needs reads that wait for writers");

        var session = $"jobs_reconcile_{Guid.NewGuid():N}";
        await _ExecuteAsync(
            $"CREATE EVENT SESSION [{session}] ON SERVER ADD EVENT sqlserver.xml_deadlock_report "
                + "ADD TARGET package0.ring_buffer (SET max_memory = 16384) WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);",
            ct
        );

        try
        {
            await _ExecuteAsync($"ALTER EVENT SESSION [{session}] ON SERVER STATE = START;", ct);

            // The control proves that the session captures this database's deadlocks before it is trusted to show none.
            await _DeadlockOnPurposeAsync(ct);
            await _WaitForControlReportAsync(session, ct);
            await _ExecuteAsync($"ALTER EVENT SESSION [{session}] ON SERVER STATE = STOP;", ct);
            await _ExecuteAsync($"ALTER EVENT SESSION [{session}] ON SERVER STATE = START;", ct);

            // A victim that runs out of retries fails its call. The reports below say which statements met, so the calls
            // are awaited again only after them.
            var completions = new List<Task>();

            for (var round = 0; round < rounds; round++)
            {
                var parents = await _SeedFinishedParentsAsync(host, parentsPerRound, ct);
                Task completion = Task.WhenAll(
                    parents.Select(id => host.Persistence.ApplyParentTerminalRunConditionsAsync(id, ct))
                );
                _ = await Task.WhenAny(completion);
                // Read here, so that a failed report assertion leaves no unobserved failure behind.
                _ = completion.Exception;
                completions.Add(completion);
            }

            // Events arrive in order, so once a second control shows up every earlier deadlock has too.
            await _DeadlockOnPurposeAsync(ct);
            var reports = await _WaitForControlReportAsync(session, ct);

            reports
                .Where(x => !_IsControl(x))
                .Select(x => x.ToString())
                .Should()
                .BeEmpty("completions of different parents must not wait on each other");
            await Task.WhenAll(completions);
        }
        finally
        {
            await _ExecuteAsync($"DROP EVENT SESSION [{session}] ON SERVER;", CancellationToken.None);
            await _ExecuteAsync("DROP TABLE IF EXISTS [dbo].[deadlock_control];", CancellationToken.None);
        }
    }

    // A finished parent with a due child, which the reconcile re-stamps and so locks in the due-time index, and a
    // later one that stays put.
    private async Task<Guid[]> _SeedFinishedParentsAsync(
        StartedJobsHost host,
        int count,
        CancellationToken ct,
        bool withSettledWait = false
    )
    {
        var waitIds = new List<Guid>();
        var parents = Enumerable
            .Range(0, count)
            .Select(_ =>
            {
                var parent = _NewJob(scheduledAt: null);
                parent.Children =
                [
                    .. ((int[])[2020, 2099]).Select(year =>
                    {
                        var child = _NewJob(new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero));
                        child.RunCondition = RunCondition.OnSuccess;
                        return child;
                    }),
                ];

                if (withSettledWait)
                {
                    var wait = _NewJob(scheduledAt: null);
                    var released = _NewJob(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
                    released.RunCondition = RunCondition.OnSuccess;
                    wait.Children = [released];
                    parent.Children.Add(wait);
                    waitIds.Add(wait.Id);
                }

                return parent;
            })
            .ToArray();

        await host.Persistence.AddTimeJobsAsync(parents, ct);

        foreach (var parent in parents)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Succeeded' WHERE \"Id\" = @id;",
                ct,
                ("@id", parent.Id)
            );
        }

        foreach (var waitId in waitIds)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Succeeded', \"Function\" = @function WHERE \"Id\" = @id;",
                ct,
                ("@function", JobContract.WorkflowWaitFunction),
                ("@id", waitId)
            );
        }

        return [.. parents.Select(x => x.Id)];
    }

    private static TimeJobEntity _NewJob(DateTimeOffset? scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "reconcile-deadlock",
            ScheduledAt = scheduledAt,
        };

    private async Task<bool> _ReadSnapshotReadsAsync(CancellationToken ct)
    {
        await using var connection = (SqlConnection)fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID();";
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private async Task _DeadlockOnPurposeAsync(CancellationToken ct)
    {
        await _ExecuteAsync(
            "DROP TABLE IF EXISTS [dbo].[deadlock_control]; "
                + "CREATE TABLE [dbo].[deadlock_control] (id int PRIMARY KEY, n int); "
                + "INSERT INTO [dbo].[deadlock_control] VALUES (1, 0), (2, 0);",
            ct
        );

        await using var first = (SqlConnection)fixture.CreateConnection();
        await using var second = (SqlConnection)fixture.CreateConnection();
        await first.OpenAsync(ct);
        await second.OpenAsync(ct);
        await using var firstTransaction = (SqlTransaction)await first.BeginTransactionAsync(ct);
        await using var secondTransaction = (SqlTransaction)await second.BeginTransactionAsync(ct);
        await _UpdateControlRowAsync(firstTransaction, id: 1, ct);
        await _UpdateControlRowAsync(secondTransaction, id: 2, ct);

        var crossing = async () =>
            await Task.WhenAll(
                _UpdateControlRowAsync(firstTransaction, id: 2, ct),
                _UpdateControlRowAsync(secondTransaction, id: 1, ct)
            );

        (await crossing.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(1205);
    }

    private static async Task _UpdateControlRowAsync(SqlTransaction transaction, int id, CancellationToken ct)
    {
        await using var command = transaction.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE [dbo].[deadlock_control] SET n = n + 1 WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static bool _IsControl(XElement report) =>
        report.ToString().Contains("deadlock_control", StringComparison.Ordinal);

    private async Task<XElement[]> _WaitForControlReportAsync(string session, CancellationToken ct)
    {
        return await Eventually.UntilAsync(
            async token => await _ReadReportsAsync(session, token),
            reports => reports.Any(_IsControl),
            timeout: TimeSpan.FromSeconds(30),
            interval: TimeSpan.FromMilliseconds(200),
            cancellationToken: ct
        );
    }

    // The session hears the whole server, and other collections run beside this one on databases of their own.
    private async Task<XElement[]> _ReadReportsAsync(string session, CancellationToken ct)
    {
        await using var connection = (SqlConnection)fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT CAST(t.target_data AS nvarchar(max)) FROM sys.dm_xe_session_targets AS t "
            + "JOIN sys.dm_xe_sessions AS s ON s.address = t.event_session_address "
            + "WHERE s.name = @session AND t.target_name = 'ring_buffer';";
        command.Parameters.AddWithValue("@session", session);
        var data = (string)(await command.ExecuteScalarAsync(ct))!;

        return
        [
            .. XDocument
                .Parse(data)
                .Descendants("deadlock")
                .Where(deadlock =>
                    deadlock
                        .Descendants("process")
                        .Any(x =>
                            string.Equals(
                                (string?)x.Attribute("currentdbname"),
                                fixture.DatabaseName,
                                StringComparison.Ordinal
                            )
                        )
                ),
        ];
    }

    // The plan is fetched only for this database's own statements: asking for every cached plan also reaches databases
    // other test runs are dropping, which SQL Server refuses.
    private async Task<string?> _ReadCachedPlanAsync(string statement, CancellationToken ct)
    {
        await using var connection = (SqlConnection)fixture.CreateConnection();
        await connection.OpenAsync(ct);
        var handle = await _FindPlanHandleAsync(connection, statement, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(query_plan AS nvarchar(max)) FROM sys.dm_exec_query_plan(@handle);";
        command.Parameters.AddWithValue("@handle", handle);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<byte[]> _FindPlanHandleAsync(
        SqlConnection connection,
        string statement,
        CancellationToken ct
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cp.plan_handle, st.text
            FROM sys.dm_exec_cached_plans AS cp
            CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st
            CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS pa
            WHERE pa.attribute = 'dbid' AND TRY_CAST(pa.value AS int) = DB_ID();
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            // A parameterized statement is cached behind its parameter declarations.
            if (!await reader.IsDBNullAsync(1, ct) && reader.GetString(1).EndsWith(statement, StringComparison.Ordinal))
            {
                return (byte[])reader[0];
            }
        }

        throw new InvalidOperationException($"No cached plan for: {statement}");
    }

    private static string[] _ScannedTimeJobsIndexes(string plan) =>
        [
            .. XDocument
                .Parse(plan)
                .Descendants(_ShowPlanNs + "RelOp")
                .Where(x =>
                    (string?)x.Attribute("PhysicalOp") is "Index Scan" or "Clustered Index Scan" or "Table Scan"
                )
                .Select(x => x.Elements().Elements(_ShowPlanNs + "Object").FirstOrDefault())
                .Where(x => string.Equals((string?)x?.Attribute("Table"), "[TimeJobs]", StringComparison.Ordinal))
                .Select(x => (string?)x!.Attribute("Index") ?? "heap"),
        ];

    // A seek on "is not null" is reported as a seek but reads the children of every job.
    private static string[] _UnboundedTimeJobsSeeks(string plan) =>
        [
            .. XDocument
                .Parse(plan)
                .Descendants(_ShowPlanNs + "IndexScan")
                .Where(x =>
                    string.Equals(
                        (string?)x.Element(_ShowPlanNs + "Object")?.Attribute("Table"),
                        "[TimeJobs]",
                        StringComparison.Ordinal
                    )
                )
                .Descendants(_ShowPlanNs + "SeekKeys")
                .Where(x =>
                    !x.Elements(_ShowPlanNs + "Prefix")
                        .Any(p => string.Equals((string?)p.Attribute("ScanType"), "EQ", StringComparison.Ordinal))
                    && (x.Element(_ShowPlanNs + "StartRange") is null || x.Element(_ShowPlanNs + "EndRange") is null)
                )
                .Select(x => x.ToString()),
        ];

    private async Task _ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = (SqlConnection)fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test SQL built from literals and a generated session name.
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(ct);
    }

    // The reconcile's searches for children are the only transactional reads that filter on the run condition.
    private sealed class _ChildReadCapture : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.Transaction is not null
                && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
                && command.CommandText.Contains("[RunCondition]", StringComparison.Ordinal)
            )
            {
                Commands.Enqueue(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
