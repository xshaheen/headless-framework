// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Tests;

[Collection<PostgreSqlTabularFixture>]
public sealed class PostgreSqlTabularConformanceTests(PostgreSqlTabularFixture fixture)
    : TabularImportConformanceTests<PostgreSqlTabularFixture>(fixture)
{
    [Fact]
    public async Task should_use_filtered_retention_index_in_postgresql_query_plan()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();
        await new SchemaRunner(sp.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        await using var connection = (NpgsqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);

        await using var disableSeqScan = new NpgsqlCommand("SET enable_seqscan = off;", connection);
        await disableSeqScan.ExecuteNonQueryAsync(AbortToken);

        var table = $"\"{HeadlessStorageDefaults.Schema}\".tabular_import_runs";
        var completed = (short)TabularImportStatus.Completed;
        var failed = (short)TabularImportStatus.Failed;
        var expired = (short)TabularImportStatus.Expired;
        var cancelled = (short)TabularImportStatus.Cancelled;
        var active = (short)RowLeaseState.Active;

        await using var explain = new NpgsqlCommand(
            $"""
            EXPLAIN (FORMAT JSON)
            SELECT tenant_id, import_id, blob_container, blob_path, blob_deleted, updated_at
            FROM {table}
            WHERE status IN ({completed}, {failed}, {expired}, {cancelled})
              AND lease_state <> {active}
              AND updated_at <= clock_timestamp() - interval '7 days'
            ORDER BY updated_at ASC, tenant_id ASC, import_id ASC
            LIMIT 100;
            """,
            connection
        );

        var planJson = (string)(await explain.ExecuteScalarAsync(AbortToken))!;
        planJson.Should().Contain("ix_tabular_import_runs_retention");
    }

    [Fact]
    public async Task should_reapply_step_four_ddl_idempotently()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();

        var contributions = sp.GetServices<SchemaContribution>().ToArray();
        await new SchemaRunner(contributions).ApplyAsync(AbortToken);

        var step4 = contributions
            .SelectMany(static c => c.Steps)
            .Single(static s => string.Equals(s.Version, "4", StringComparison.Ordinal));
        var step5 = contributions
            .SelectMany(static c => c.Steps)
            .Single(static s => string.Equals(s.Version, "5", StringComparison.Ordinal));

        await using var connection = (NpgsqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);
        await using (var cmd = new NpgsqlCommand(step4.Sql, connection))
        {
            var act = () => cmd.ExecuteNonQueryAsync(AbortToken);
            await act.Should().NotThrowAsync();
        }

        await using (var cmd = new NpgsqlCommand(step5.Sql, connection))
        {
            var act = () => cmd.ExecuteNonQueryAsync(AbortToken);
            await act.Should().NotThrowAsync();
        }
    }

    [Fact]
    public async Task should_fail_completion_instead_of_reporting_completed_when_hook_leaves_postgresql_transaction_aborted()
    {
        var hookState = new AbortedTransactionHookState { AbortFirst = true };
        var (sp, _, _) = await CreateHostAsync(configureServices: services =>
        {
            services.AddSingleton(hookState);
            services.AddScoped<ITabularImportExecutionHook, AbortedTransactionCompletingHook>();
        });
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nPG-ABORT,5.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "pg-abort.csv",
                Content = stream,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // Hook swallows a SQL error that leaves the PostgreSQL transaction in 25P02 aborted state and returns normally.
        // CompleteConfirmAsync must detect the aborted transaction before COMMIT and fail rather than silently rolling back.
        var actFirst = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();

        var ex = await actFirst.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be("25P02");

        var afterAborted = await inspector.GetAsync(staged.ImportId, AbortToken);
        afterAborted!.Status.Should().Be(TabularImportStatus.Confirming);
        hookState.PostCommitCalls.Should().Be(0);

        // Retry succeeds cleanly once the hook no longer aborts the transaction.
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        hookState.PostCommitCalls.Should().Be(1);
    }

    private sealed class AbortedTransactionHookState
    {
        public bool AbortFirst { get; set; }
        public int PostCommitCalls { get; set; }
    }

    private sealed class AbortedTransactionCompletingHook(AbortedTransactionHookState state)
        : ITabularImportExecutionHook
    {
        public async ValueTask OnCompletingAsync(
            Headless.UnitOfWork.IUnitOfWork unitOfWork,
            TabularImportRun completingRun,
            CancellationToken cancellationToken
        )
        {
            if (!state.AbortFirst)
            {
                return;
            }

            state.AbortFirst = false;
            var relational = (Headless.UnitOfWork.IRelationalUnitOfWorkResource)unitOfWork.Resource!;
            await using var badCmd = relational.Connection.CreateCommand();
            badCmd.Transaction = relational.Transaction;
            badCmd.CommandText = "SELECT 1 / 0;";
            try
            {
                await badCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException)
            {
                // Intentionally swallow SQL error to simulate a hook leaving the PG transaction aborted.
            }
        }

        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken)
        {
            state.PostCommitCalls++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task should_skip_locked_expired_run_during_sweep_claim()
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

        var table = $"\"{HeadlessStorageDefaults.Schema}\".tabular_import_runs";
        await using var lockConn = (NpgsqlConnection)Fixture.CreateConnection();
        await lockConn.OpenAsync(AbortToken);
        await using var lockTx = await lockConn.BeginTransactionAsync(AbortToken);

        await using (
            var lockCmd = new NpgsqlCommand(
                $"SELECT 1 FROM {table} WHERE tenant_id = @t AND import_id = @i FOR UPDATE;",
                lockConn,
                lockTx
            )
        )
        {
            lockCmd.Parameters.AddWithValue("t", lockedRun.TenantId);
            lockCmd.Parameters.AddWithValue("i", lockedRun.ImportId);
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
}
