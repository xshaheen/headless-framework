// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.MultiTenancy;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

[Collection<SqlServerTabularFixture>]
public sealed class SqlServerTabularConformanceTests(SqlServerTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerTabularFixture>(fixture)
{
    [Fact]
    public async Task should_seek_filtered_retention_index_and_avoid_deadlocks_under_rcsi_off_concurrent_imports()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular =>
        {
            Fixture.ConfigureTabular(tabular);
            tabular.ConfigureOptions(o =>
            {
                o.DeleteStagedBlobOnComplete = true;
                o.Retention.Window = TimeSpan.FromDays(7);
                o.Retention.BatchSize = 50;
                o.Retention.MaxBatchesPerRun = 5;
            });
        });
        await using var sp = services.BuildServiceProvider();
        await new SchemaRunner(sp.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        await using var connection = (SqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);

        // Confirm RCSI = OFF so reader/writer lock-ordering deadlocks are genuinely exercised.
        await using (
            var rcsiCmd = new SqlCommand(
                "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME();",
                connection
            )
        )
        {
            var rcsiOn = (bool)(await rcsiCmd.ExecuteScalarAsync(AbortToken))!;
            rcsiOn.Should().BeFalse();
        }

        // Capture ShowPlanXML on the store's actual rendered initial AND cursor-paged candidate queries.
        var store = (RelationalTabularImportStore)sp.GetRequiredService<ITabularImportStore>();
        var dialect = SqlServerDialect.Instance;

        var initialPlan = await _CapturePlanXmlAsync(connection, store.FindRetentionCandidatesSql, cmd =>
        {
            dialect.AddDuration(cmd, "Retention", TimeSpan.FromDays(7));
            dialect.AddParameter(cmd, "BatchSize", SqlColumnType.Int32, 100);
        });
        initialPlan.Should().Contain("IX_TabularImportRuns_Retention").And.Contain("Index Seek");

        var cursorPlan = await _CapturePlanXmlAsync(connection, store.FindRetentionCandidatesAfterCursorSql, cmd =>
        {
            dialect.AddDuration(cmd, "Retention", TimeSpan.FromDays(7));
            dialect.AddParameter(cmd, "BatchSize", SqlColumnType.Int32, 100);
            dialect.AddParameter(
                cmd,
                "AfterUpdatedAt",
                SqlColumnType.Timestamp,
                new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            dialect.AddParameter(
                cmd,
                "AfterTenantId",
                SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                ""
            );
            dialect.AddParameter(
                cmd,
                "AfterImportId",
                SqlColumnType.KeyText(TabularImportFieldLimits.ImportIdMaxLength),
                "a"
            );
        });
        cursorPlan.Should().Contain("IX_TabularImportRuns_Retention").And.Contain("Index Seek");

        // Concurrent RCSI = OFF writer/retention purge proof: confirm live imports while retention drains aged runs.
        var (hostSp, _, _) = await CreateHostAsync(configureOptions: o =>
        {
            o.DeleteStagedBlobOnComplete = true;
            o.Retention.Window = TimeSpan.FromDays(7);
            o.Retention.BatchSize = 5;
            o.Retention.MaxBatchesPerRun = 10;
        });
        await using var _ = hostSp;

        var pipeline = hostSp.GetRequiredService<ITabularImportPipeline>();
        var retention = hostSp.GetRequiredService<ITabularImportRetention>();
        var currentTenant = hostSp.GetRequiredService<ICurrentTenant>();

        var tenantId = $"rcsi-{Guid.NewGuid():N}";
        using var __ = currentTenant.Change(tenantId);

        var agedKeys = new List<(string, string)>();
        for (var i = 0; i < 12; i++)
        {
            await using var s = new MemoryStream(Encoding.UTF8.GetBytes($"sku,price\nOLD-{i},10\n"));
            var staged = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = $"old-{i}.csv",
                    Content = s,
                },
                AbortToken
            );
            await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
            var confirmed = await pipeline.ConfirmAsync(
                staged.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = staged.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
            agedKeys.Add((confirmed.Run.TenantId, confirmed.Run.ImportId));
        }

        await Fixture.AgeRunsUpdatedAtAsync(agedKeys, TimeSpan.FromDays(14), AbortToken);

        var writerTask = Task.Run(
            async () =>
            {
                using var ___ = currentTenant.Change(tenantId);
                for (var i = 0; i < 6; i++)
                {
                    await using var s = new MemoryStream(Encoding.UTF8.GetBytes($"sku,price\nLIVE-{i},20\n"));
                    var staged = await pipeline.StageAsync(
                        new TabularImportStageRequest
                        {
                            ImportType = "catalog.products",
                            Format = TabularFormat.Csv,
                            FileName = $"live-{i}.csv",
                            Content = s,
                        },
                        AbortToken
                    );
                    await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
                    await pipeline.ConfirmAsync(
                        staged.ImportId,
                        new TabularImportConfirmRequest
                        {
                            ExpectedContentSha256 = staged.ContentSha256,
                            Mode = TabularConfirmMode.Inline,
                        },
                        AbortToken
                    );
                }
            },
            AbortToken
        );

        var purgeTask = Task.Run(async () => await retention.PurgeAsync(AbortToken), AbortToken);
        await Task.WhenAll(writerTask, purgeTask);

        // READPAST intentionally skips rows/pages transiently locked by concurrent writers; a follow-up pass after
        // writers settle drains every remaining aged run cleanly without deadlocking live imports.
        var totalDeleted = (await purgeTask).DeletedRuns;
        totalDeleted += (await retention.PurgeAsync(AbortToken)).DeletedRuns;
        totalDeleted.Should().Be(12);
    }

    private async Task<string> _CapturePlanXmlAsync(
        SqlConnection connection,
        string sql,
        Action<SqlCommand> bindParameters
    )
    {
        await using (var xmlOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        string? planXml = null;
        try
        {
            await using var query = new SqlCommand(sql, connection);
            bindParameters(query);

            await using var reader = await query.ExecuteReaderAsync(AbortToken);
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (
                        reader.FieldCount == 1
                        && reader.GetValue(0) is string xml
                        && xml.Contains("ShowPlanXML", StringComparison.Ordinal)
                    )
                    {
                        planXml = xml;
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }
        finally
        {
            await using var xmlOff = new SqlCommand("SET STATISTICS XML OFF;", connection);
            await xmlOff.ExecuteNonQueryAsync(CancellationToken.None);
        }

        planXml.Should().NotBeNull();
        return planXml!;
    }

    [Fact]
    public async Task should_skip_locked_expired_run_during_sweep_claim_under_rcsi_off()
    {
        var (sp, _, _) = await CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();

        await using var lockedStream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nL1,1.00\n"));
        var lockedRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "locked.csv",
                Content = lockedStream,
            },
            AbortToken
        );

        await using var unlockedStream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nU1,1.00\n"));
        var unlockedRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "unlocked.csv",
                Content = unlockedStream,
            },
            AbortToken
        );

        await Fixture.AdvanceStoreClockAsync(
            lockedRun.TenantId,
            lockedRun.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );
        await Fixture.AdvanceStoreClockAsync(
            unlockedRun.TenantId,
            unlockedRun.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );

        var table = $"[{HeadlessStorageDefaults.Schema}].[TabularImportRuns]";
        await using var lockConn = (SqlConnection)Fixture.CreateConnection();
        await lockConn.OpenAsync(AbortToken);
        await using var lockTx = (SqlTransaction)await lockConn.BeginTransactionAsync(AbortToken);

        await using (
            var lockCmd = new SqlCommand(
                $"SELECT 1 FROM {table} WITH (UPDLOCK, ROWLOCK) WHERE [TenantId] = @t AND [ImportId] = @i;",
                lockConn,
                lockTx
            )
        )
        {
            lockCmd.Parameters.AddWithValue("@t", lockedRun.TenantId);
            lockCmd.Parameters.AddWithValue("@i", lockedRun.ImportId);
            var lockedRow = await lockCmd.ExecuteScalarAsync(AbortToken);
            lockedRow.Should().NotBeNull();
        }

        var firstClaim = await store.ClaimExpiredForSweepAsync(
            batchSize: 10,
            includeCompleted: false,
            cancellationToken: AbortToken
        );
        firstClaim.Candidates.Select(static c => c.Key.ImportId).Should().Contain(unlockedRun.ImportId);
        firstClaim.Candidates.Select(static c => c.Key.ImportId).Should().NotContain(lockedRun.ImportId);

        await lockTx.RollbackAsync(AbortToken);

        var secondClaim = await store.ClaimExpiredForSweepAsync(
            batchSize: 10,
            includeCompleted: false,
            cancellationToken: AbortToken
        );
        secondClaim.Candidates.Select(static c => c.Key.ImportId).Should().Contain(lockedRun.ImportId);
    }

    [Fact]
    public async Task should_reapply_step_five_ddl_idempotently()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();

        var contributions = sp.GetServices<SchemaContribution>().ToArray();
        await new SchemaRunner(contributions).ApplyAsync(AbortToken);

        var step5 = contributions
            .SelectMany(static c => c.Steps)
            .Single(static s => string.Equals(s.Version, "5", StringComparison.Ordinal));

        await using var connection = (SqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);
        await using var cmd = new SqlCommand(step5.Sql, connection);

        var act = () => cmd.ExecuteNonQueryAsync(AbortToken);
        await act.Should().NotThrowAsync();
    }
}

[Collection<SqlServerRcsiTabularFixture>]
public sealed class SqlServerRcsiTabularConformanceTests(SqlServerRcsiTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerRcsiTabularFixture>(fixture)
{
    [Fact]
    public async Task should_return_committed_run_from_get_async_while_another_transaction_holds_row_lock()
    {
        var (sp, _, _) = await CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var store = sp.GetRequiredService<ITabularImportStore>();
        var unitOfWorkFactory = sp.GetRequiredService<Headless.UnitOfWork.IUnitOfWorkFactory>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nLOCK-1,10.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "locked.csv",
                Content = ms,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        var key = new TabularImportRunKey(staged.TenantId, staged.ImportId);

        await using var conn = Fixture.CreateConnection();
        await conn.OpenAsync(AbortToken);
        await Fixture.RunOwnedAsync(
            unitOfWorkFactory,
            conn,
            async unit =>
            {
                // Hold an exclusive row lock on the run inside an open transaction.
                await store.TryBeginConfirmAsync(
                    unit,
                    key,
                    staged.ContentSha256,
                    TabularConfirmMode.Job,
                    allowInvalidRows: false,
                    cancellationToken: AbortToken
                );

                // Single-row GetAsync must return the committed snapshot rather than skipping the locked row as NotFound.
                var fetched = await inspector.GetAsync(staged.ImportId, AbortToken);
                fetched.Should().NotBeNull();
                fetched!.ImportId.Should().Be(staged.ImportId);
                fetched.Status.Should().Be(TabularImportStatus.Previewed);
            },
            AbortToken
        );
    }
}
