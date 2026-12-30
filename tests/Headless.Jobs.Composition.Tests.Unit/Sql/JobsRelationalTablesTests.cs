// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;

namespace Tests.Sql;

public sealed class JobsRelationalTablesTests : TestBase
{
    private const string _Schema = "jobs";

    // PostgreSQL silently truncates a longer identifier, so two names could collide and the schema check would miss both.
    private const int _PostgreSqlIdentifierBytes = 63;

    private static readonly string[] _PascalTableNames =
    [
        "TimeJobs",
        "CronJobs",
        "CronJobOccurrences",
        "TimeJobIdempotencyReservations",
        "TimeJobAttempts",
        "CronJobOccurrenceAttempts",
        "WorkflowInstances",
        "JobValues",
        "JobSignalKeys",
        "JobSignalQuotaBuckets",
        "JobCompensationDescriptors",
        "JobWorkflowEvents",
        "SchedulePolicies",
    ];

    [Fact]
    public void should_keep_every_postgresql_identifier_within_the_engine_limit()
    {
        var tables = new JobsRelationalTables(PostgreSqlDialect.Instance, _Schema);

        var identifiers = tables
            .All.SelectMany(static table => table.ColumnNames.Concat(table.ConstraintNames).Append(table.TableName))
            .ToArray();

        identifiers.Should().NotBeEmpty();
        identifiers.Should().NotContain(name => Encoding.UTF8.GetByteCount(name) > _PostgreSqlIdentifierBytes);
    }

    [Fact]
    public void should_name_the_sql_server_tables_in_pascal_case()
    {
        var tables = new JobsRelationalTables(SqlServerDialect.Instance, _Schema);

        tables.All.Select(static table => table.TableName).Should().Equal(_PascalTableNames);
        tables.TimeJobs.Sql.Should().Be("[jobs].[TimeJobs]");
        tables.TimeJobs.ParentId.Should().Be("[ParentId]");
    }

    [Fact]
    public void should_prefix_the_snake_case_sqlite_tables_with_the_schema()
    {
        var tables = new JobsRelationalTables(SqliteDialect.Instance, _Schema);

        tables.TimeJobs.Sql.Should().Be("\"jobs_time_jobs\"");
        tables.TimeJobs.ParentId.Should().Be("\"parent_id\"");
        tables.All.Should().OnlyContain(static table => table.Sql.StartsWith("\"jobs_", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void should_not_repeat_a_table_or_constraint_name(string engine)
    {
        var dialect = _Dialect(engine);
        var tables = new JobsRelationalTables(dialect, _Schema);

        tables.All.Should().OnlyHaveUniqueItems(static table => table.TableName);
        tables.All.SelectMany(static table => table.ConstraintNames).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void should_never_assign_ownership_or_tracing_columns_when_a_time_job_is_edited(string engine)
    {
        var dialect = _Dialect(engine);
        var tables = new JobsRelationalTables(dialect, _Schema);
        var table = tables.TimeJobs;

        var sql = RelationalJobPersistenceProvider.UpdateTimeJobSql(tables);

        var assignments = sql[..sql.LastIndexOf(" WHERE ", StringComparison.Ordinal)];
        assignments.Should().Contain($"{table.Function} = ");
        assignments.Should().Contain($"{table.ChangedAt} = {dialect.NextChangeMarker(table.ChangedAt)}");

        string[] immutable =
        [
            table.TenantId,
            table.WorkflowId,
            table.JoinId,
            table.JoinPolicy,
            table.CorrelationId,
            table.CausationId,
            table.TraceParent,
        ];

        foreach (var column in immutable)
        {
            assignments.Should().NotContain(column);
        }
    }

    [Fact]
    public void should_store_retry_delays_and_decision_paths_as_json_arrays()
    {
        TimeSpan[] delays = [TimeSpan.FromSeconds(1.5), TimeSpan.FromDays(2)];
        string[] paths = ["approve", "say \"no\""];

        var storedDelays = JobsStoreJson.Serialize(delays);
        var storedPaths = JobsStoreJson.Serialize(paths);

        storedDelays.Should().Be("""["00:00:01.5000000","2.00:00:00"]""");
        JobsStoreJson.DeserializeDelays(storedDelays).Should().Equal(delays);
        JobsStoreJson.DeserializeStrings(storedPaths).Should().Equal(paths);
        JobsStoreJson.Serialize((TimeSpan[]?)null).Should().BeNull();
        JobsStoreJson.DeserializeStrings(null).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void should_advance_the_change_marker_once_on_every_row_write(string engine)
    {
        var dialect = _Dialect(engine);
        var tables = new JobsRelationalTables(dialect, _Schema);
        var table = tables.TimeJobs;
        var set = JobsRowSet.For(tables, table).Null(table.ProgressPercent);

        var first = set.Assignments();
        var second = set.Assignments();

        second.Should().Be(first);
        first
            .Should()
            .Be($"{table.ProgressPercent} = NULL, {table.ChangedAt} = {dialect.NextChangeMarker(table.ChangedAt)}");
    }

    public static TheoryData<string> Engines()
    {
        return ["PostgreSql", "SqlServer", "Sqlite"];
    }

    private static ISqlDialect _Dialect(string engine)
    {
        return engine switch
        {
            "PostgreSql" => PostgreSqlDialect.Instance,
            "SqlServer" => SqlServerDialect.Instance,
            "Sqlite" => SqliteDialect.Instance,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown database engine."),
        };
    }
}
