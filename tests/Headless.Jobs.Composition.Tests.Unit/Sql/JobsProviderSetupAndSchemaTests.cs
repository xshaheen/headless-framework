// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Headless;
using Headless.Coordination;
using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.Jobs.PostgreSql;
using Headless.Jobs.Sqlite;
using Headless.Jobs.SqlServer;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests.Sql;

public sealed partial class JobsProviderSetupAndSchemaTests : TestBase
{
    public enum Engine
    {
        PostgreSql,
        SqlServer,
        Sqlite,
    }

    public enum Overload
    {
        Section,
        ConnectionString,
        Configuration,
        Options,
        OptionsWithServices,
    }

    private const string _Schema = "jobs";

    private static readonly DateTimeOffset _Instant = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("headless-jobs-providers-");

    public static TheoryData<Engine, Overload> EveryOverload()
    {
        var data = new TheoryData<Engine, Overload>();

        foreach (var engine in Enum.GetValues<Engine>())
        {
            foreach (var overload in Enum.GetValues<Overload>())
            {
                data.Add(engine, overload);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryOverload))]
    public async Task should_store_jobs_in_the_database_each_overload_names(Engine engine, Overload overload)
    {
        var connectionString = _ConnectionString(engine, "named-by-overload");
        var configuration = _Configuration($"Headless:Jobs:{engine}:ConnectionString", connectionString);
        var services = _Services();

        if (overload is Overload.Section)
        {
            services.AddSingleton(configuration);
        }

        services.AddHeadlessJobs(jobs =>
            _Use(jobs, engine, overload, connectionString, configuration.GetSection($"Headless:Jobs:{engine}"))
        );
        await using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<RelationalJobsStorage>();
        await using var connection = storage.CreateConnection();

        connection.ConnectionString.Should().Contain("named-by-overload");
        storage.Provider.ProviderName.Should().Be($"Use{engine}");
        provider.GetRequiredService<SchemaContribution>().Feature.Should().Be("Jobs");
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    [InlineData(Engine.Sqlite)]
    public async Task should_fall_back_to_the_shared_sql_connection(Engine engine)
    {
        var connectionString = _ConnectionString(engine, "shared-by-the-host");
        var services = _Services();

        _ = engine switch
        {
            Engine.PostgreSql => services.AddPostgreSqlSql(connectionString),
            Engine.SqlServer => services.AddSqlServerSql(connectionString),
            _ => services.AddSqliteSql(connectionString),
        };

        services.AddHeadlessJobs(jobs => _Use(jobs, engine, Overload.Section));
        await using var provider = services.BuildServiceProvider();

        await using var connection = provider.GetRequiredService<RelationalJobsStorage>().CreateConnection();

        connection.ConnectionString.Should().Contain("shared-by-the-host");
    }

    [Fact]
    public async Task should_open_every_connection_from_the_shared_postgresql_data_source()
    {
        await using var dataSource = NpgsqlDataSource.Create(_ConnectionString(Engine.PostgreSql, "from-data-source"));
        var services = _Services();
        services.AddPostgreSqlSql(dataSource);
        services.AddHeadlessJobs(jobs => jobs.UsePostgreSql());
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<PostgreSqlJobsOptions>>().Value;
        await using var store = provider.GetRequiredService<RelationalJobsStorage>().CreateConnection();
        await using var schema = provider.GetRequiredService<SchemaContribution>().CreateConnection();

        options.DataSource.Should().BeSameAs(dataSource);
        options.ConnectionString.Should().BeEmpty();
        store.ConnectionString.Should().Contain("from-data-source");
        schema.ConnectionString.Should().Contain("from-data-source");
    }

    [Theory]
    [InlineData(Engine.PostgreSql, SequentialGuidType.Version7, true, true)]
    [InlineData(Engine.SqlServer, SequentialGuidType.SqlServer, true, true)]
    [InlineData(Engine.Sqlite, SequentialGuidType.Version7, false, false)]
    public async Task should_declare_what_the_engine_supports(
        Engine engine,
        SequentialGuidType guidKind,
        bool keyed,
        bool clusterConcurrency
    )
    {
        var services = _Services();
        services.AddHeadlessJobs(jobs =>
            _Use(jobs, engine, Overload.ConnectionString, _ConnectionString(engine, "capabilities"))
        );
        await using var provider = services.BuildServiceProvider();

        var relational = provider.GetRequiredService<RelationalJobsStorage>().Provider;
        var checks = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        relational.GuidKind.Should().Be(guidKind);
        relational.SupportsKeyedAndIdempotency.Should().Be(keyed);
        relational.SupportsWorkflowSignals.Should().BeTrue();
        relational.SupportsClusterConcurrency.Should().Be(clusterConcurrency);
        relational.PackageName.Should().Be($"Headless.Jobs.{engine}");
        checks.Should().Contain(check => check.Name == relational.HealthCheckName);
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    [InlineData(Engine.Sqlite)]
    public void should_refuse_a_second_durable_store(Engine engine)
    {
        var services = _Services();
        var other = engine is Engine.Sqlite ? Engine.PostgreSql : Engine.Sqlite;

        var act = () =>
            services.AddHeadlessJobs(jobs =>
            {
                _Use(jobs, engine, Overload.ConnectionString, _ConnectionString(engine, "first"));
                _Use(jobs, other, Overload.ConnectionString, _ConnectionString(other, "second"));
            });

        act.Should().Throw<InvalidOperationException>().WithMessage($"*Use{engine}(...) is already registered*");
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    [InlineData(Engine.Sqlite)]
    public async Task should_require_a_connection(Engine engine)
    {
        var services = _Services();
        services.AddHeadlessJobs(jobs => _Use(jobs, engine, Overload.Options, connectionString: ""));
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<RelationalJobsStorage>();

        act.Should().Throw<OptionsValidationException>().WithMessage("*connection string is required*");
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    [InlineData(Engine.Sqlite)]
    public async Task should_refuse_a_schema_name_the_engine_cannot_hold(Engine engine)
    {
        var services = _Services();
        services.AddHeadlessJobs(jobs =>
        {
            jobs.ConfigureStorage(storage => storage.Schema = "jobs; drop");
            _Use(jobs, engine, Overload.ConnectionString, _ConnectionString(engine, "schema"));
        });
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<JobsStorageOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    [InlineData(Engine.Sqlite)]
    public async Task should_define_every_table_column_and_constraint_the_store_names(Engine engine)
    {
        await using var provider = _Host(engine, _ConnectionString(engine, "ddl"));

        var contribution = provider.GetRequiredService<SchemaContribution>();
        var sql = contribution.Steps.Should().ContainSingle().Which.Sql;
        var tables = _Tables(provider);

        foreach (var table in tables.All)
        {
            sql.Should().Contain(table.Sql);
            table.Columns.Should().OnlyContain(column => sql.Contains(column + " "));
            table.ConstraintNames.Should().OnlyContain(name => sql.Contains(table.Identifier(name)));
        }

        contribution.Objects.Should().HaveCount(tables.All.Count);
        // Job rows are application data: only the definitions the seed writes survive a reset, so a kept cron definition
        // never outlives the schedule policy it names.
        // SQLite has no schemas, so its contribution names each table with the schema as a prefix.
        contribution
            .HostStateTables.Should()
            .SatisfyRespectively(
                table => table.Should().EndWith(tables.CronJobs.TableName),
                table => table.Should().EndWith(tables.SchedulePolicies.TableName)
            );
    }

    [Theory]
    [MemberData(nameof(CommandTimeoutBounds))]
    public async Task should_bound_the_command_timeout_of_every_relational_store(
        Engine engine,
        int milliseconds,
        bool valid
    )
    {
        var connectionString = _ConnectionString(engine, "timeout");
        var timeout = TimeSpan.FromMilliseconds(milliseconds);
        var services = _Services();
        services.AddHeadlessJobs(jobs =>
        {
            _ = engine switch
            {
                Engine.PostgreSql => jobs.UsePostgreSql(options =>
                {
                    options.ConnectionString = connectionString;
                    options.CommandTimeout = timeout;
                }),
                Engine.SqlServer => jobs.UseSqlServer(options =>
                {
                    options.ConnectionString = connectionString;
                    options.CommandTimeout = timeout;
                }),
                _ => jobs.UseSqlite(options =>
                {
                    options.ConnectionString = connectionString;
                    options.CommandTimeout = timeout;
                }),
            };
        });
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<RelationalJobsStorage>();

        if (valid)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<OptionsValidationException>();
        }
    }

    public static TheoryData<Engine, int, bool> CommandTimeoutBounds()
    {
        var data = new TheoryData<Engine, int, bool>();

        foreach (var engine in Enum.GetValues<Engine>())
        {
            data.Add(engine, 0, false);
            data.Add(engine, -1, false);
            data.Add(engine, 1, true);
            data.Add(engine, 3_600_000, true);
            data.Add(engine, 3_600_001, false);
        }

        return data;
    }

    [Fact]
    public async Task should_keep_every_postgresql_identifier_within_the_engine_limit()
    {
        await using var provider = _Host(Engine.PostgreSql, _ConnectionString(Engine.PostgreSql, "ddl"));
        var sql = provider.GetRequiredService<SchemaContribution>().Steps[0].Sql;

        var identifiers = _QuotedIdentifier.Matches(sql).Select(match => match.Groups["name"].Value).ToArray();

        identifiers.Should().NotBeEmpty();
        identifiers.Should().NotContain(name => Encoding.UTF8.GetByteCount(name) > 63);
    }

    // Columns that hold keys or identifiers, which every server must compare byte for byte.
    private static readonly string[] _KeyColumns =
    [
        "Function",
        "ContractVersion",
        "CorrelationId",
        "TenantId",
        "BusinessKey",
        "IntentFingerprint",
        "FingerprintAlgorithm",
        "EvaluationFingerprint",
        "StepName",
        "ResultName",
        "ResultVersion",
        "DecisionPath",
        "SelectedDecisionPath",
        "SignalName",
        "SignalVersion",
        "SignalOccurrence",
        "FailureFingerprint",
        "LeaseHolder",
        "ScopeKey",
        "IdempotencyKey",
        "Name",
        "RootFunction",
        "Version",
        "Occurrence",
        "ExpectedVersion",
        "PayloadVersion",
        "PayloadDigest",
        "OperationKey",
        "RequestDigest",
        "Actor",
    ];

    [Fact]
    public async Task should_compare_sql_server_key_text_byte_for_byte()
    {
        await using var provider = _Host(Engine.SqlServer, _ConnectionString(Engine.SqlServer, "ddl"));
        var sql = provider.GetRequiredService<SchemaContribution>().Steps[0].Sql;

        var keys = _SqlServerTextColumn
            .Matches(sql)
            .Where(match => _KeyColumns.Contains(match.Groups["column"].Value, StringComparer.Ordinal))
            .ToArray();

        keys.Select(match => match.Groups["column"].Value).Distinct().Should().BeEquivalentTo(_KeyColumns);
        keys.Should().OnlyContain(match => match.Groups["collation"].Value == "Latin1_General_100_BIN2");
        sql.Should().NotContain("_UTF8");
    }

    [Fact]
    public async Task should_compare_postgresql_key_text_byte_for_byte()
    {
        var keyColumns = _KeyColumns.Select(PostgreSqlDialect.Instance.Name).ToArray();
        await using var provider = _Host(Engine.PostgreSql, _ConnectionString(Engine.PostgreSql, "ddl"));
        var sql = provider.GetRequiredService<SchemaContribution>().Steps[0].Sql;

        var keys = _PostgreSqlTextColumn
            .Matches(sql)
            .Where(match => keyColumns.Contains(match.Groups["column"].Value, StringComparer.Ordinal))
            .ToArray();

        keys.Select(match => match.Groups["column"].Value).Distinct().Should().BeEquivalentTo(keyColumns);
        keys.Should().OnlyContain(match => match.Groups["collation"].Value == "C");
    }

    [Fact]
    public async Task should_not_key_the_sql_server_time_job_schedule_index_by_status()
    {
        await using var provider = _Host(Engine.SqlServer, _ConnectionString(Engine.SqlServer, "ddl"));
        var sql = provider.GetRequiredService<SchemaContribution>().Steps[0].Sql;

        // With READ_COMMITTED_SNAPSHOT off, a status change would otherwise lock this index while a claim walks it.
        sql.Should()
            .Contain(
                "CREATE NONCLUSTERED INDEX [IX_TimeJobs_ScheduledAt_Id] ON [jobs].[TimeJobs] ([ScheduledAt], [Id]);"
            );
    }

    [Fact]
    public async Task should_create_the_sqlite_schema_once_and_verify_it()
    {
        await using var provider = _Host(Engine.Sqlite, _SqliteFile("apply.db"));
        var contribution = provider.GetRequiredService<SchemaContribution>();
        var runner = new SchemaRunner([contribution]);

        var first = await runner.ApplyAsync(AbortToken);
        var second = await runner.ApplyAsync(AbortToken);
        var mismatches = await runner.VerifyAsync(AbortToken);

        first.AppliedSteps.Should().ContainSingle();
        second.AppliedSteps.Should().BeEmpty();
        mismatches.Should().BeEmpty();

        await using var connection = new SqliteConnection(_SqliteFile("apply.db"));
        await connection.OpenAsync(AbortToken);
        var indexes = await _ReadNamesAsync(connection, "SELECT name FROM sqlite_master WHERE type = 'index'");

        var declared = new List<string>();

        foreach (var table in _Tables(provider).All)
        {
            var columns = await _ReadNamesAsync(
                connection,
                $"SELECT name FROM pragma_table_info('{_Schema}_{table.TableName}')"
            );
            columns.Should().BeEquivalentTo(table.ColumnNames);
            declared.AddRange(
                table
                    .ConstraintNames.Where(name =>
                        name.StartsWith("ix_", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("ux_", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("uq_", StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(table.Identifier)
            );
        }

        // Identifier quotes the schema-prefixed name the catalog stores.
        declared.Should().NotBeEmpty();
        indexes.Should().Contain(declared.Select(name => name.Trim('"')));
    }

    [Fact]
    public async Task should_export_a_sqlite_script_that_is_safe_to_run_twice()
    {
        await using var provider = _Host(Engine.Sqlite, _SqliteFile("export.db"));
        var contribution = provider.GetRequiredService<SchemaContribution>();
        var script = new SchemaRunner([contribution]).ExportScript(contribution.Dialect);

        await using var connection = new SqliteConnection(_SqliteFile("export.db"));
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = script;

        await command.ExecuteNonQueryAsync(AbortToken);
        var again = () => command.ExecuteNonQueryAsync(AbortToken);

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_round_trip_a_time_job_through_the_sqlite_schema()
    {
        await using var provider = _Host(Engine.Sqlite, _SqliteFile("round-trip.db"));
        await new SchemaRunner([provider.GetRequiredService<SchemaContribution>()]).ApplyAsync(AbortToken);
        var store = provider.GetRequiredService<IJobPersistenceProvider>();
        var job = new TimeJobEntity
        {
            Id = Guid.Parse("0195e3c1-0000-7000-8000-000000000001"),
            Function = "billing.charge",
            ContractVersion = "1",
            Request = [1, 2, 3],
            ScheduledAt = _Instant,
            Retries = 2,
            RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1)],
        };

        await store.AddTimeJobsAsync([job], AbortToken);
        var stored = await store.GetTimeJobByIdAsync(job.Id, AbortToken);

        stored.Should().NotBeNull();
        stored!.Request.Should().Equal(job.Request);
        stored.ScheduledAt.Should().Be(_Instant);
        stored.RetryDelays.Should().Equal(job.RetryDelays);
    }

    [Fact]
    public async Task should_open_an_owned_unit_of_work_on_a_store_connection()
    {
        await using var provider = _Host(Engine.Sqlite, _SqliteFile("unit.db"));
        var storage = provider.GetRequiredService<RelationalJobsStorage>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = storage.CreateConnection();
        await connection.OpenAsync(AbortToken);

        await using var unit = await storage.Provider.BeginOwnedUnit(factory, connection, AbortToken);
        var bound = connection.UnitOfWork();
        await unit.CompleteAsync(AbortToken);

        bound.Should().BeSameAs(unit);
        unit.State.Should().Be(UnitOfWorkState.Completed);
    }

    protected override ValueTask DisposeAsyncCore()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);

        return base.DisposeAsyncCore();
    }

    private static ServiceCollection _Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());

        return services;
    }

    private static ServiceProvider _Host(Engine engine, string connectionString)
    {
        var services = _Services();
        services.AddHeadlessJobs(jobs =>
        {
            jobs.ConfigureStorage(storage => storage.Schema = _Schema);
            _Use(jobs.DisableBackgroundServices(), engine, Overload.ConnectionString, connectionString);
        });

        return services.BuildServiceProvider();
    }

    private static JobsRelationalTables _Tables(IServiceProvider provider)
    {
        var relational = provider.GetRequiredService<RelationalJobsStorage>().Provider;

        return new JobsRelationalTables(relational.Dialect, _Schema);
    }

    private string _SqliteFile(string name)
    {
        return $"Data Source={Path.Combine(_directory.FullName, name)}";
    }

    private static string _ConnectionString(Engine engine, string marker)
    {
        return engine switch
        {
            Engine.PostgreSql => $"Host={marker};Database=jobs;Username=jobs",
            Engine.SqlServer => $"Server={marker};Database=jobs;Integrated Security=true",
            _ => $"Data Source={marker}.db",
        };
    }

    private static IConfiguration _Configuration(string key, string value)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value })
            .Build();
    }

    private static void _Use(
        JobsOptionsBuilder jobs,
        Engine engine,
        Overload overload,
        string connectionString = "",
        IConfiguration? section = null
    )
    {
        _ = engine switch
        {
            Engine.PostgreSql => overload switch
            {
                Overload.Section => jobs.UsePostgreSql(),
                Overload.ConnectionString => jobs.UsePostgreSql(connectionString),
                Overload.Configuration => jobs.UsePostgreSql(section!),
                Overload.Options => jobs.UsePostgreSql(o => o.ConnectionString = connectionString),
                _ => jobs.UsePostgreSql((o, _) => o.ConnectionString = connectionString),
            },
            Engine.SqlServer => overload switch
            {
                Overload.Section => jobs.UseSqlServer(),
                Overload.ConnectionString => jobs.UseSqlServer(connectionString),
                Overload.Configuration => jobs.UseSqlServer(section!),
                Overload.Options => jobs.UseSqlServer(o => o.ConnectionString = connectionString),
                _ => jobs.UseSqlServer((o, _) => o.ConnectionString = connectionString),
            },
            _ => overload switch
            {
                Overload.Section => jobs.UseSqlite(),
                Overload.ConnectionString => jobs.UseSqlite(connectionString),
                Overload.Configuration => jobs.UseSqlite(section!),
                Overload.Options => jobs.UseSqlite(o => o.ConnectionString = connectionString),
                _ => jobs.UseSqlite((o, _) => o.ConnectionString = connectionString),
            },
        };
    }

    private async Task<string[]> _ReadNamesAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var names = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            names.Add(reader.GetString(0));
        }

        return [.. names];
    }

    [GeneratedRegex("\"(?<name>[^\"]+)\"", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _QuotedIdentifier { get; }

    [GeneratedRegex(
        @"\[(?<column>\w+)\] nvarchar\(\d+\)( COLLATE (?<collation>\w+))?",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _SqlServerTextColumn { get; }

    [GeneratedRegex(
        "\"(?<column>\\w+)\" varchar\\(\\d+\\)( COLLATE \"(?<collation>\\w+)\")?",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _PostgreSqlTextColumn { get; }
}
