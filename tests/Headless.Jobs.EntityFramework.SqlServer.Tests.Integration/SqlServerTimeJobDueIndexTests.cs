// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins the SQL Server due-time index <c>IX_TimeJobs_ScheduledAt_Id</c> to <c>(ScheduledAt, Id)</c> without
/// <c>Status</c> so that a status write in an open claim transaction takes no lock on the due-time index and cannot
/// deadlock with a concurrent reader under <c>READ_COMMITTED_SNAPSHOT OFF</c>.
/// </summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerTimeJobDueIndexTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    private const string _IndexName = "IX_TimeJobs_ScheduledAt_Id";
    private const string _ClaimableIndexName = "IX_TimeJobs_ScheduledAt_Id_Claimable";

    [Fact]
    public async Task due_time_index_has_only_scheduled_at_and_id_columns_beside_the_claimable_index()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sql-due-index-schema",
            start: false,
            cancellationToken: ct
        );

        var indexColumns = await fixture.QueryRowsAsync(
            $"""
            SELECT c.name, ic.is_included_column
            FROM sys.indexes AS i
            INNER JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID('{fixture.QualifiedTimeJobsTable}')
              AND i.name = '{_IndexName}'
            ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id;
            """,
            static (reader, _) => Task.FromResult((Name: reader.GetString(0), IsIncluded: reader.GetBoolean(1))),
            ct
        );

        indexColumns
            .Where(static x => !x.IsIncluded)
            .Select(static x => x.Name)
            .Should()
            .Equal(nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id));
        indexColumns
            .Should()
            .NotContain(
                static x => x.IsIncluded,
                "carrying Status even as an included column forces claims to update this index"
            );

        var claimableFilter = (
            await fixture.QueryRowsAsync(
                $"""
                SELECT i.filter_definition
                FROM sys.indexes AS i
                WHERE i.object_id = OBJECT_ID('{fixture.QualifiedTimeJobsTable}')
                  AND i.name = '{_ClaimableIndexName}';
                """,
                static (reader, _) => Task.FromResult(reader.IsDBNull(0) ? null : reader.GetString(0)),
                ct
            )
        ).SingleOrDefault();

        claimableFilter.Should().NotBeNull("the filtered claimable index must remain beside the due-time index");
    }

    [Fact]
    public async Task open_status_update_does_not_block_due_time_index_seek_under_rcsi_off()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-due-index-lock", start: false, cancellationToken: ct);

        var isRcsiOn = (
            await fixture.QueryRowsAsync(
                "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID();",
                static (reader, _) => Task.FromResult(reader.GetBoolean(0)),
                ct
            )
        ).Single();
        isRcsiOn.Should().BeFalse("this guard exercises READ_COMMITTED_SNAPSHOT OFF locking");

        var jobId = Guid.NewGuid();
        var scheduledAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await fixture.SeedTimeJobAsync(
            jobId,
            "due-index-guard",
            (int)JobStatus.Idle,
            ownerId: null,
            ct,
            scheduledAt: scheduledAt
        );

        await using var writer = (SqlConnection)fixture.CreateConnection();
        await writer.OpenAsync(ct);
        await using var tx = (SqlTransaction)await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var update = writer.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = $"UPDATE {fixture.QualifiedTimeJobsTable} SET [Status] = 'Queued' WHERE [Id] = @id;";
            update.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = jobId });
            (await update.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        // With LOCK_TIMEOUT 0, a covering seek on IX_TimeJobs_ScheduledAt_Id fails immediately with error 1222 if the
        // open Status update holds a lock on the index, and returns immediately when Status is not in the index.
        await using var reader = (SqlConnection)fixture.CreateConnection();
        await reader.OpenAsync(ct);
        await using var select = reader.CreateCommand();
        select.CommandText = $"""
            SET LOCK_TIMEOUT 0;
            SELECT [Id]
            FROM {fixture.QualifiedTimeJobsTable} WITH (INDEX([{_IndexName}]))
            WHERE [ScheduledAt] = @scheduledAt;
            """;
        select.Parameters.Add(new SqlParameter("@scheduledAt", SqlDbType.DateTimeOffset) { Value = scheduledAt });

        var seen = await select.ExecuteScalarAsync(ct);
        seen.Should().Be(jobId);

        await tx.RollbackAsync(ct);
    }

    [Fact]
    public void every_sql_server_model_path_builds_the_due_time_index_without_status()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance));
        services.AddSingleton(new JobsStorageOptions { Schema = HeadlessStorageDefaults.Schema });
        using var provider = services.BuildServiceProvider();

        // 1. Standalone JobsDbContext.
        var jobsDbOptions = new DbContextOptionsBuilder<JobsDbContext>()
            .UseSqlServer("Server=localhost;Database=model_only")
            .UseApplicationServiceProvider(provider)
            .EnableServiceProviderCaching(false)
            .Options;
        using (var jobsDb = new JobsDbContext(jobsDbOptions))
        {
            _AssertDueIndexWithoutStatus(jobsDb.GetService<IDesignTimeModel>().Model, "standalone JobsDbContext");
        }

        // 2. Application DbContext with JobsModelCustomizer.
        var customizerModel = JobsModelNaming.BuildDesignTimeModel(SqlServerDialect.Instance, static db =>
            db.UseSqlServer("Server=localhost;Database=model_only")
        );
        _AssertDueIndexWithoutStatus(customizerModel, "JobsModelCustomizer");

        // 3. Consumer-managed / design-time DbContext constructing TimeJobConfigurations without providerName.
        var manualOptions = new DbContextOptionsBuilder<_ManualSqlServerJobsDbContext>()
            .UseSqlServer("Server=localhost;Database=model_only")
            .UseApplicationServiceProvider(provider)
            .EnableServiceProviderCaching(false)
            .Options;
        using var manualDb = new _ManualSqlServerJobsDbContext(manualOptions);
        _AssertDueIndexWithoutStatus(
            manualDb.GetService<IDesignTimeModel>().Model,
            "manual TimeJobConfigurations without providerName"
        );
    }

    private static void _AssertDueIndexWithoutStatus(IModel model, string path)
    {
        var entity = model.FindEntityType(typeof(TimeJobEntity))!;
        var index = entity
            .GetIndexes()
            .Single(ix => string.Equals(ix.GetDatabaseName(), _IndexName, StringComparison.Ordinal));

        index
            .Properties.Select(static p => p.Name)
            .Should()
            .Equal(
                [nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id)],
                "{0} must omit Status from {1}",
                path,
                _IndexName
            );
        index
            .FindAnnotation("SqlServer:Include")
            .Should()
            .BeNull("{0} must not include Status in {1}", path, _IndexName);

        var claimable = entity
            .GetIndexes()
            .Single(ix => string.Equals(ix.GetDatabaseName(), _ClaimableIndexName, StringComparison.Ordinal));
        claimable.GetFilter().Should().NotBeNull("{0} must keep {1} filtered", path, _ClaimableIndexName);
    }

    private sealed class _ManualSqlServerJobsDbContext(DbContextOptions<_ManualSqlServerJobsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(
                new TimeJobConfigurations<TimeJobEntity>(
                    HeadlessStorageDefaults.Schema,
                    StorageNamingStyle.PascalCase,
                    "Latin1_General_100_BIN2"
                )
            );
            modelBuilder.FinalizeJobsModel<TimeJobEntity>(this);
        }
    }
}
