// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Blobs;
using Headless.Hosting.Schema;
using Headless.MultiTenancy;
using Headless.Tabular;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

/// <summary>
/// Shared provider conformance suite for <c>Headless.Tabular</c> ledger stores (InMemory, PostgreSQL, SQL Server).
/// </summary>
public abstract class TabularImportConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, ITabularImportFixture
{
    protected TFixture Fixture { get; } = fixture;

    [Fact]
    public async Task should_stage_preview_confirm_and_commit_chunks_with_idempotent_reconfirm()
    {
        var (sp, blobs, state) = await _CreateHostAsync(chunkSize: 2);
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        state.Existing["SKU-2"] = 10.00m;
        state.Existing["SKU-3"] = 30.00m;

        var csv = "sku,price\nSKU-1,5.50\nSKU-2,12.00\nSKU-3,30.00\nSKU-4,40.00\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "products.csv",
                Content = ms,
                OwnerId = "user-1",
            },
            AbortToken
        );

        staged.Status.Should().Be(TabularImportStatus.Staged);
        staged.ContentSha256.Should().HaveLength(64);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        var preview = await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        preview.Run.Status.Should().Be(TabularImportStatus.Previewed);
        preview.Headers.Should().Equal("sku", "price");
        preview.Errors.Should().BeEmpty();
        preview.Run.Progress.TotalRows.Should().Be(4);
        preview.Run.Progress.PreviewNewCount.Should().Be(2);
        preview.Run.Progress.PreviewUpdateCount.Should().Be(1);
        preview.Run.Progress.PreviewSkipCount.Should().Be(1);
        preview.Run.Progress.PreviewInvalidCount.Should().Be(0);

        // Wrong SHA-256 is refused with coded hash mismatch.
        var badHash = new string('0', 64);
        var actBadHash = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest { ExpectedContentSha256 = badHash },
                    AbortToken
                )
                .AsTask();
        var hashEx = await actBadHash.Should().ThrowAsync<TabularException>();
        hashEx.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportHashMismatch);

        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            AbortToken
        );

        confirmed.NewlyConfirmed.Should().BeTrue();
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.Progress.LastCommittedRow.Should().Be(4);
        confirmed.Run.Progress.CommittedNewCount.Should().Be(2);
        confirmed.Run.Progress.CommittedUpdateCount.Should().Be(1);
        confirmed.Run.Progress.CommittedSkipCount.Should().Be(1);
        confirmed.Run.Progress.CommittedTotalCount.Should().Be(4);

        state.CommittedSkus.Should().Equal("SKU-1", "SKU-2", "SKU-3", "SKU-4");

        // Re-confirming the same staged file & hash is idempotent.
        var reconfirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            AbortToken
        );
        reconfirmed.NewlyConfirmed.Should().BeFalse();
        reconfirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        state.CommittedSkus.Should().HaveCount(4);

        var inspected = await inspector.GetAsync(staged.ImportId, AbortToken);
        inspected.Should().NotBeNull();
        inspected!.Status.Should().Be(TabularImportStatus.Completed);
    }

    [Fact]
    public async Task should_resume_after_crash_at_chunk_three_without_duplicate_rows()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, leaseDuration: TimeSpan.FromMinutes(2));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var csv = "sku,price\nA1,1.00\nA2,2.00\nA3,3.00\nA4,4.00\nA5,5.00\nA6,6.00\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "resume.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // Simulate a worker crash during chunk 3 (after chunks 1 and 2 — rows 1..4 — committed durably).
        state.FailOnChunkNumber = 3;

        var actCrash = () =>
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

        await actCrash.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Simulated crash*");

        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var midRun = await inspector.GetAsync(staged.ImportId, AbortToken);
        midRun.Should().NotBeNull();
        midRun!.Status.Should().Be(TabularImportStatus.Confirming);
        midRun.Progress.LastCommittedRow.Should().Be(4);
        state.CommittedSkus.Should().Equal("A1", "A2", "A3", "A4");

        // Clear simulated crash and advance store clock past lease duration so a new worker takes over.
        state.FailOnChunkNumber = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(5), AbortToken);

        var resumed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        resumed.Status.Should().Be(TabularImportStatus.Completed);
        resumed.Progress.LastCommittedRow.Should().Be(6);
        resumed.Progress.CommittedNewCount.Should().Be(6);

        // Zero duplicate rows: chunks 1 and 2 were skipped on resume; only chunk 3 (A5, A6) executed.
        state.CommittedSkus.Should().Equal("A1", "A2", "A3", "A4", "A5", "A6");
    }

    [Fact]
    public async Task should_commit_or_rollback_enlisted_checkpoint_atomically_with_unit_of_work()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, enlistInUnitOfWork: true);
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var csv = "sku,price\nU1,1.00\nU2,2.00\nU3,3.00\nU4,4.00\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "uow.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // Roll back the unit of work on chunk 2 AFTER calling chunk.CommitCheckpointAsync(unit).
        state.RollbackAfterEnlistedCheckpointOnChunk = 2;

        var act = () =>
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

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Rolled back chunk*");

        // Chunk 1 committed (LastCommittedRow = 2); chunk 2 rolled back so LastCommittedRow stayed at 2!
        var mid = await inspector.GetAsync(staged.ImportId, AbortToken);
        mid!.Progress.LastCommittedRow.Should().Be(2);
        mid.Progress.CommittedNewCount.Should().Be(2);

        state.RollbackAfterEnlistedCheckpointOnChunk = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(10), AbortToken);

        var finished = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        finished.Status.Should().Be(TabularImportStatus.Completed);
        finished.Progress.LastCommittedRow.Should().Be(4);
        finished.Progress.CommittedNewCount.Should().Be(4);
    }

    [Fact]
    public async Task should_expire_abandoned_previews_and_delete_blobs_with_retry_on_delete_failure()
    {
        var (sp, blobs, _) = await _CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nE1,1.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "expiring.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(20), AbortToken);

        // Confirming an expired preview fails with g:tabular_import_expired.
        var actConfirm = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest { ExpectedContentSha256 = staged.ContentSha256 },
                    AbortToken
                )
                .AsTask();
        var ex = await actConfirm.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportExpired);

        // First sweep simulates transient blob storage failure -> run marked Expired, blob delete retried next sweep.
        blobs.FailDeletes = true;
        var sweep1 = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep1.ExpiredRuns.Should().BeGreaterThanOrEqualTo(1);
        sweep1.FailedBlobDeletes.Should().BeGreaterThanOrEqualTo(1);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        // Second sweep succeeds and deletes the abandoned blob.
        blobs.FailDeletes = false;
        var sweep2 = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep2.DeletedBlobs.Should().BeGreaterThanOrEqualTo(1);
        sweep2.FailedBlobDeletes.Should().Be(0);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();

        var after = await inspector.GetAsync(staged.ImportId, AbortToken);
        after!.Status.Should().Be(TabularImportStatus.Expired);
        after.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_isolate_tenants_and_support_inspector_filtering_and_cancel()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();
        var tenantA = $"t-a-{Guid.NewGuid():N}";
        var tenantB = $"t-b-{Guid.NewGuid():N}";

        TabularImportRun runA1;
        TabularImportRun runA2;
        using (currentTenant.Change(tenantA))
        {
            await using var ms1 = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nT1,1.00\n"));
            runA1 = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "a1.csv",
                    Content = ms1,
                    OwnerId = "owner-1",
                },
                AbortToken
            );

            await using var ms2 = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nT2,2.00\n"));
            runA2 = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "a2.csv",
                    Content = ms2,
                    OwnerId = "owner-2",
                },
                AbortToken
            );

            (await pipeline.CancelAsync(runA2.ImportId, AbortToken)).Should().BeTrue();
            (await pipeline.CancelAsync(runA2.ImportId, AbortToken)).Should().BeFalse();
        }

        using (currentTenant.Change(tenantB))
        {
            // Tenant B cannot see Tenant A's runs.
            (await inspector.GetAsync(runA1.ImportId, AbortToken)).Should().BeNull();
            var pageB = await inspector.ListAsync(cancellationToken: AbortToken);
            pageB.Items.Should().BeEmpty();
        }

        using (currentTenant.Change(tenantA))
        {
            var counts = await inspector.GetCountsAsync("catalog.products", AbortToken);
            counts.Staged.Should().Be(1);
            counts.Cancelled.Should().Be(1);
            counts.Total.Should().Be(2);

            var page1 = await inspector.ListAsync(new TabularImportQuery { PageSize = 1, Offset = 0 }, AbortToken);
            page1.Items.Should().ContainSingle();
            page1.HasMore.Should().BeTrue();

            var cancelledOnly = await inspector.ListAsync(
                new TabularImportQuery { Status = TabularImportStatus.Cancelled, OwnerId = "owner-2" },
                AbortToken
            );
            cancelledOnly.Items.Should().ContainSingle(r => r.ImportId == runA2.ImportId);
        }
    }

    private async Task<(
        ServiceProvider Provider,
        InMemoryTestBlobStorage Blobs,
        TestProductHandlerState State
    )> _CreateHostAsync(
        int chunkSize = 100,
        TimeSpan? previewTtl = null,
        TimeSpan? leaseDuration = null,
        bool enlistInUnitOfWork = false
    )
    {
        var services = new ServiceCollection();
        var blobs = new InMemoryTestBlobStorage();
        var state = new TestProductHandlerState { EnlistInUnitOfWork = enlistInUnitOfWork, Fixture = Fixture };

        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(state);

        if (Fixture is InMemoryTabularFixture memFixture)
        {
            memFixture.RegisterClock(services);
        }

        services.AddHeadlessTabularImports(tabular =>
        {
            Fixture.ConfigureTabular(tabular);
            tabular.Configure(options =>
            {
                options.ChunkSize = chunkSize;
                options.SweepInterval = null;
                if (previewTtl is { } ttl)
                {
                    options.DefaultPreviewTtl = ttl;
                }

                if (leaseDuration is { } lease)
                {
                    options.ConfirmLeaseDuration = lease;
                }
            });
            tabular.AddImportHandler<TestProductImportHandler, TestProductRow>("catalog.products");
        });

        var sp = services.BuildServiceProvider();

        // Provision schema contributions for relational providers.
        var contributions = sp.GetServices<SchemaContribution>().ToArray();
        if (contributions.Length > 0)
        {
            await new SchemaRunner(contributions).ApplyAsync(AbortToken);
        }

        return (sp, blobs, state);
    }

    protected sealed record TestProductRow(string Sku, decimal Price);

    protected sealed class TestProductHandlerState
    {
        public Dictionary<string, decimal> Existing { get; } = [with(StringComparer.Ordinal)];
        public ConcurrentQueue<string> CommittedSkus { get; } = new();
        public int? FailOnChunkNumber { get; set; }
        public int? RollbackAfterEnlistedCheckpointOnChunk { get; set; }
        public bool EnlistInUnitOfWork { get; init; }
        public required ITabularImportFixture Fixture { get; init; }
        private int _chunkCounter;

        public int NextChunkNumber() => Interlocked.Increment(ref _chunkCounter);
    }

    protected sealed class TestProductImportHandler(TestProductHandlerState state, IUnitOfWorkFactory unitOfWorkFactory)
        : ITabularImportHandler<TestProductRow>
    {
        public string ImportType => "catalog.products";

        public ValueTask<TabularImportValidationResult<TestProductRow>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var sku = row.GetString("sku");
            var priceRaw = row.GetString("price");

            if (string.IsNullOrWhiteSpace(sku))
            {
                return ValueTask.FromResult(
                    TabularImportValidationResult<TestProductRow>.Invalid(
                        new TabularRowError
                        {
                            RowNumber = row.RowNumber,
                            Column = "sku",
                            Code = "product:sku_required",
                            Message = "SKU is required.",
                            RawValue = sku,
                        }
                    )
                );
            }

            if (!decimal.TryParse(priceRaw, NumberStyles.Number, culture, out var price) || price < 0)
            {
                return ValueTask.FromResult(
                    TabularImportValidationResult<TestProductRow>.Invalid(
                        new TabularRowError
                        {
                            RowNumber = row.RowNumber,
                            Column = "price",
                            Code = "product:invalid_price",
                            Message = "Price must be a non-negative decimal.",
                            RawValue = priceRaw,
                        }
                    )
                );
            }

            return ValueTask.FromResult(
                TabularImportValidationResult<TestProductRow>.Valid(new TestProductRow(sku, price), sku)
            );
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<TestProductRow>> rows,
            CancellationToken cancellationToken
        )
        {
            var map = new Dictionary<string, TabularRowOutcome>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                map[row.MatchKey] =
                    !state.Existing.TryGetValue(row.MatchKey, out var currentPrice) ? TabularRowOutcome.New
                    : currentPrice == row.Value.Price ? TabularRowOutcome.Skip
                    : TabularRowOutcome.Update;
            }

            return ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(map);
        }

        public async ValueTask CommitChunkAsync(
            TabularImportChunk<TestProductRow> chunk,
            CancellationToken cancellationToken
        )
        {
            var chunkNumber = state.NextChunkNumber();

            if (state.FailOnChunkNumber == chunkNumber)
            {
                throw new InvalidOperationException($"Simulated crash on chunk {chunkNumber}.");
            }

            if (state.EnlistInUnitOfWork)
            {
                await using var connection = state.Fixture.CreateConnection();
                if (connection is not null)
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                await using var unit = await state
                    .Fixture.BeginOwnedAsync(unitOfWorkFactory, connection, cancellationToken)
                    .ConfigureAwait(false);

                await chunk.CommitCheckpointAsync(unit, cancellationToken).ConfigureAwait(false);

                if (state.RollbackAfterEnlistedCheckpointOnChunk == chunkNumber)
                {
                    await unit.RollbackAsync().ConfigureAwait(false);
                    throw new InvalidOperationException($"Rolled back chunk {chunkNumber}.");
                }

                await unit.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var row in chunk.Rows)
            {
                state.CommittedSkus.Enqueue(row.MatchKey);
                state.Existing[row.MatchKey] = row.Value.Price;
            }
        }
    }
}
