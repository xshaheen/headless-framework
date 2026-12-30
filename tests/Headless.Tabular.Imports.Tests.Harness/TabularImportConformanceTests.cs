// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Transactions;
using AwesomeAssertions;
using Headless.Blobs;
using Headless.Hosting.Schema;
using Headless.MultiTenancy;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

/// <summary>
/// Shared provider conformance suite for <c>Headless.Tabular</c> ledger stores (InMemory, PostgreSQL, SQL Server).
/// </summary>
public abstract partial class TabularImportConformanceTests<TFixture>(TFixture fixture) : TestBase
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
        confirmed.Run.Progress.LastCommittedRow.Should().Be(5);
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
    public async Task should_keep_a_staged_import_when_a_callers_transaction_scope_rolls_back()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        TabularImportRun staged;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            staged = await _StageAndPreviewAsync(pipeline, "sku,price\nSKU-1,5.50\n");
        }

        var stored = await sp.GetRequiredService<ITabularImportInspector>().GetAsync(staged.ImportId, AbortToken);
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(TabularImportStatus.Previewed);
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

        // Simulate a worker crash during chunk 3 (after chunks 1 and 2 — rows 2..5 — committed durably).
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
        midRun.Progress.LastCommittedRow.Should().Be(5);
        state.CommittedSkus.Should().Equal("A1", "A2", "A3", "A4");

        // Clear simulated crash and advance store clock past lease duration so a new worker takes over.
        state.FailOnChunkNumber = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(5), AbortToken);

        var resumed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        resumed.Status.Should().Be(TabularImportStatus.Completed);
        resumed.Progress.LastCommittedRow.Should().Be(7);
        resumed.Progress.CommittedNewCount.Should().Be(6);

        // Zero duplicate rows: chunks 1 and 2 were skipped on resume; only chunk 3 (A5, A6) executed.
        state.CommittedSkus.Should().Equal("A1", "A2", "A3", "A4", "A5", "A6");
    }

    [Fact]
    public async Task should_reject_concurrent_execute_confirm_on_same_host_with_lease_conflict()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, leaseDuration: TimeSpan.FromMinutes(2));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nC1,1.00\nC2,2.00\n");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.AfterDomainWrite = async chunkNumber =>
        {
            if (chunkNumber == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(AbortToken).ConfigureAwait(false);
            }
        };

        var firstTask = pipeline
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

        await entered.Task.WaitAsync(AbortToken);

        try
        {
            var actSecond = () => pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask();
            var conflict = await actSecond.Should().ThrowAsync<TabularException>();
            conflict.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);
        }
        finally
        {
            release.TrySetResult();
        }

        var first = await firstTask;
        first.Run.Status.Should().Be(TabularImportStatus.Completed);
        state.CommittedSkus.Should().Equal("C1", "C2");
    }

    [Fact]
    public async Task should_resume_immediately_after_crash_without_advancing_clock()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, leaseDuration: TimeSpan.FromMinutes(5));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var staged = await _StageAndPreviewAsync(
            pipeline,
            "sku,price\nI1,1.00\nI2,2.00\nI3,3.00\nI4,4.00\nI5,5.00\nI6,6.00\n"
        );

        state.FailOnChunkNumber = 3;
        var actCrash = () => _ConfirmInlineAsync(pipeline, staged);
        await actCrash.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Simulated crash*");

        // The failed attempt released its lease, so the next worker resumes at once without advancing the clock.
        state.FailOnChunkNumber = null;
        var resumed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        resumed.Status.Should().Be(TabularImportStatus.Completed);
        resumed.Progress.LastCommittedRow.Should().Be(7);
        resumed.Progress.CommittedNewCount.Should().Be(6);
        state.CommittedSkus.Should().Equal("I1", "I2", "I3", "I4", "I5", "I6");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_complete_when_caller_token_cancels_right_after_last_chunk(bool enlistInUnitOfWork)
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 10, enlistInUnitOfWork: enlistInUnitOfWork);
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nL1,1.00\nL2,2.00\n");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        state.AfterDomainWrite = _ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        };

        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            cts.Token
        );

        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.Progress.LastCommittedRow.Should().Be(3);
        confirmed.Run.Progress.CommittedNewCount.Should().Be(2);

        var persisted = await inspector.GetAsync(staged.ImportId, AbortToken);
        persisted!.Status.Should().Be(TabularImportStatus.Completed);
        persisted.Progress.LastCommittedRow.Should().Be(3);
    }

    [Fact]
    public async Task should_persist_autonomous_checkpoint_and_release_lease_when_cancelled_between_chunks()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 1, enlistInUnitOfWork: false);
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nP1,1.00\nP2,2.00\n");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        state.AfterDomainWrite = chunkNumber =>
        {
            if (chunkNumber == 1)
            {
                cts.Cancel();
            }

            return ValueTask.CompletedTask;
        };

        var actCancelled = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    cts.Token
                )
                .AsTask();

        await actCancelled.Should().ThrowAsync<OperationCanceledException>();

        var mid = await inspector.GetAsync(staged.ImportId, AbortToken);
        mid!.Status.Should().Be(TabularImportStatus.Confirming);
        mid.Progress.LastCommittedRow.Should().Be(2);
        mid.Progress.CommittedNewCount.Should().Be(1);

        // Lease was released on cancellation, so retry resumes immediately at row 3 without advancing the clock.
        state.AfterDomainWrite = null;
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.Progress.LastCommittedRow.Should().Be(3);
        completed.Progress.CommittedNewCount.Should().Be(2);
        state.CommittedSkus.Should().Equal("P1", "P2");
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

        // Chunk 1 committed (LastCommittedRow = 3); chunk 2 rolled back so LastCommittedRow stayed at 3!
        var mid = await inspector.GetAsync(staged.ImportId, AbortToken);
        mid!.Progress.LastCommittedRow.Should().Be(3);
        mid.Progress.CommittedNewCount.Should().Be(2);

        state.RollbackAfterEnlistedCheckpointOnChunk = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(10), AbortToken);

        var finished = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        finished.Status.Should().Be(TabularImportStatus.Completed);
        finished.Progress.LastCommittedRow.Should().Be(5);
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
    public async Task should_complete_when_delete_on_complete_fails_and_let_sweep_delete_the_blob()
    {
        var (sp, blobs, _) = await _CreateHostAsync(configureOptions: static options =>
            options.DeleteStagedBlobOnComplete = true
        );
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nD1,1.00\n");

        // Blob deletion fails transiently on completion -> run still settles as Completed with BlobDeleted = false.
        blobs.FailDeletes = true;
        var confirmed = await _ConfirmInlineAsync(pipeline, staged);
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.BlobDeleted.Should().BeFalse();
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        // While deletes still fail, sweep retries and counts it under FailedBlobDeletes, never ExpiredRuns.
        var sweepFailed = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweepFailed.ExpiredRuns.Should().Be(0);
        sweepFailed.DeletedBlobs.Should().Be(0);
        sweepFailed.FailedBlobDeletes.Should().BeGreaterThanOrEqualTo(1);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        // Once blob storage recovers, the next sweep deletes the file while keeping status Completed.
        blobs.FailDeletes = false;
        var sweepRecovered = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweepRecovered.ExpiredRuns.Should().Be(0);
        sweepRecovered.DeletedBlobs.Should().BeGreaterThanOrEqualTo(1);
        sweepRecovered.FailedBlobDeletes.Should().Be(0);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();

        var persisted = await inspector.GetAsync(staged.ImportId, AbortToken);
        persisted!.Status.Should().Be(TabularImportStatus.Completed);
        persisted.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_completed_blobs_alone_when_delete_staged_blob_on_complete_is_off()
    {
        var (sp, blobs, _) = await _CreateHostAsync(
            previewTtl: TimeSpan.FromMinutes(10),
            configureOptions: static options => options.DeleteStagedBlobOnComplete = false
        );
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nK1,1.00\n");
        var confirmed = await _ConfirmInlineAsync(pipeline, staged);
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.BlobDeleted.Should().BeFalse();

        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(20), AbortToken);

        var sweep = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep.ExpiredRuns.Should().Be(0);
        sweep.DeletedBlobs.Should().Be(0);
        sweep.FailedBlobDeletes.Should().Be(0);
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        var persisted = await inspector.GetAsync(staged.ImportId, AbortToken);
        persisted!.Status.Should().Be(TabularImportStatus.Completed);
        persisted.BlobDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_isolate_tenants_and_support_inspector_filtering_and_cancel()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var provider = sp;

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

    [Fact]
    public async Task should_isolate_staged_blobs_when_two_tenants_stage_same_import_id()
    {
        var (sp, blobs, state) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();
        var tenantA = $"t-a-{Guid.NewGuid():N}";
        var tenantB = $"t-b-{Guid.NewGuid():N}";
        var sharedImportId = $"shared-{Guid.NewGuid():N}";
        var cancelImportId = $"cancel-{Guid.NewGuid():N}";

        TabularImportRun runA;
        TabularImportRun runB;
        using (currentTenant.Change(tenantA))
        {
            await using var msA = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nA-SKU-1,10.00\n"));
            runA = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportId = sharedImportId,
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "a.csv",
                    Content = msA,
                },
                AbortToken
            );
        }

        using (currentTenant.Change(tenantB))
        {
            await using var msB = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nB-SKU-1,20.00\n"));
            runB = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportId = sharedImportId,
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "b.csv",
                    Content = msB,
                },
                AbortToken
            );
        }

        runA.StagedBlob.Path.Should().NotBe(runB.StagedBlob.Path);
        runA.StagedBlob.Path.Should().NotContain(sharedImportId).And.NotContain(tenantA);
        runB.StagedBlob.Path.Should().NotContain(sharedImportId).And.NotContain(tenantB);

        using (currentTenant.Change(tenantA))
        {
            var previewA = await pipeline.PreviewAsync(
                sharedImportId,
                new TabularImportPreviewRequest { IncludeCellValues = true },
                AbortToken
            );
            previewA.SampleRows.Should().ContainSingle(static r => r.Key == "A-SKU-1");

            var confirmA = await pipeline.ConfirmAsync(
                sharedImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = runA.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
            confirmA.Run.Status.Should().Be(TabularImportStatus.Completed);
        }

        using (currentTenant.Change(tenantB))
        {
            var previewB = await pipeline.PreviewAsync(
                sharedImportId,
                new TabularImportPreviewRequest { IncludeCellValues = true },
                AbortToken
            );
            previewB.SampleRows.Should().ContainSingle(static r => r.Key == "B-SKU-1");

            var confirmB = await pipeline.ConfirmAsync(
                sharedImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = runB.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
            confirmB.Run.Status.Should().Be(TabularImportStatus.Completed);
        }

        state.CommittedSkus.Should().Equal("A-SKU-1", "B-SKU-1");

        // Cancelling and sweeping Tenant B's run with the same ImportId must leave Tenant A's blob intact.
        TabularImportRun keepRunA;
        using (currentTenant.Change(tenantA))
        {
            await using var msA2 = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nA-SKU-2,11.00\n"));
            keepRunA = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportId = cancelImportId,
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "a2.csv",
                    Content = msA2,
                },
                AbortToken
            );
        }

        using (currentTenant.Change(tenantB))
        {
            await using var msB2 = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nB-SKU-2,22.00\n"));
            await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportId = cancelImportId,
                    ImportType = "catalog.products",
                    Format = TabularFormat.Csv,
                    FileName = "b2.csv",
                    Content = msB2,
                },
                AbortToken
            );
            (await pipeline.CancelAsync(cancelImportId, AbortToken)).Should().BeTrue();
        }

        await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        (await blobs.ExistsAsync(keepRunA.StagedBlob, AbortToken)).Should().BeTrue();

        using (currentTenant.Change(tenantA))
        {
            var previewA2 = await pipeline.PreviewAsync(
                cancelImportId,
                new TabularImportPreviewRequest { IncludeCellValues = true },
                AbortToken
            );
            previewA2.SampleRows.Should().ContainSingle(static r => r.Key == "A-SKU-2");

            var confirmA2 = await pipeline.ConfirmAsync(
                cancelImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = keepRunA.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
            confirmA2.Run.Status.Should().Be(TabularImportStatus.Completed);
        }

        state.CommittedSkus.Should().Equal("A-SKU-1", "B-SKU-1", "A-SKU-2");
    }

    [Fact]
    public async Task should_keep_existing_staged_blob_when_duplicate_import_id_stage_fails()
    {
        var (sp, blobs, state) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var importId = $"dup-{Guid.NewGuid():N}";

        await using var firstContent = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nORIG-1,10.00\n"));
        var first = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportId = importId,
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "first.csv",
                Content = firstContent,
            },
            AbortToken
        );

        await using var duplicateContent = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nDUP-1,99.00\n"));
        var actDuplicate = () =>
            pipeline
                .StageAsync(
                    new TabularImportStageRequest
                    {
                        ImportId = importId,
                        ImportType = "catalog.products",
                        Format = TabularFormat.Csv,
                        FileName = "duplicate.csv",
                        Content = duplicateContent,
                    },
                    AbortToken
                )
                .AsTask();

        var duplicateEx = await actDuplicate.Should().ThrowAsync<TabularException>();
        duplicateEx.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportInvalidState);

        (await blobs.ExistsAsync(first.StagedBlob, AbortToken)).Should().BeTrue();

        var preview = await pipeline.PreviewAsync(
            importId,
            new TabularImportPreviewRequest { IncludeCellValues = true },
            AbortToken
        );
        preview.SampleRows.Should().ContainSingle(static r => r.Key == "ORIG-1");

        var confirmed = await pipeline.ConfirmAsync(
            importId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = first.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            AbortToken
        );
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        state.CommittedSkus.Should().Equal("ORIG-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_skipped_refused_and_invalid_rows_with_the_checkpoint(bool enlistInUnitOfWork)
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, enlistInUnitOfWork: enlistInUnitOfWork);
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        state.Existing["R2"] = 2.00m;
        state.RefusedAtCommit["R4"] = "product:duplicate_sku";

        // Row 1 is the header; data rows 2..7 are R1 (new), R2 (skip), R3 (invalid), R4 (refused), R5 (malformed), R6 (new).
        var staged = await _StageAndPreviewAsync(
            pipeline,
            "sku,price\nR1,1.00\nR2,2.00\nR3,bad\nR4,4.00\n\"R5\"x,5.00\nR6,6.00\n"
        );
        var previewRows = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        previewRows
            .Items.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 3,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Skip,
                },
                new TabularImportRowResult
                {
                    RowNumber = 4,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = "product:invalid_price",
                },
                new TabularImportRowResult
                {
                    RowNumber = 6,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Code = TabularErrors.Codes.TabularMalformedRecord,
                }
            );

        var confirmed = await _ConfirmInlineAsync(pipeline, staged);

        confirmed.Run.Progress.CommittedNewCount.Should().Be(2);
        confirmed.Run.Progress.CommittedSkipCount.Should().Be(1);
        confirmed.Run.Progress.CommittedInvalidCount.Should().Be(3);
        confirmed.Run.Progress.CommittedTotalCount.Should().Be(confirmed.Run.Progress.TotalRows);

        var all = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        all.HasMore.Should().BeFalse();
        all.Items.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 3,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Skip,
                },
                new TabularImportRowResult
                {
                    RowNumber = 4,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = "product:invalid_price",
                },
                new TabularImportRowResult
                {
                    RowNumber = 5,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Code = "product:duplicate_sku",
                },
                new TabularImportRowResult
                {
                    RowNumber = 6,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Code = TabularErrors.Codes.TabularMalformedRecord,
                }
            );

        var firstPage = await inspector.ListRowResultsAsync(
            staged.ImportId,
            new TabularImportRowResultQuery { Outcome = TabularRowOutcome.Invalid, PageSize = 2 },
            AbortToken
        );
        firstPage.HasMore.Should().BeTrue();
        firstPage.Items.Select(static r => r.RowNumber).Should().Equal(4, 5);

        var lastPage = await inspector.ListRowResultsAsync(
            staged.ImportId,
            new TabularImportRowResultQuery
            {
                Outcome = TabularRowOutcome.Invalid,
                PageSize = 2,
                AfterRowNumber = 5,
            },
            AbortToken
        );
        lastPage.HasMore.Should().BeFalse();
        lastPage.Items.Select(static r => r.RowNumber).Should().Equal(6);

        using (sp.GetRequiredService<ICurrentTenant>().Change($"other-{Guid.NewGuid():N}"))
        {
            var foreign = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
            foreign.Items.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task should_not_store_row_results_of_a_rolled_back_chunk_and_store_them_once_after_resume()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, enlistInUnitOfWork: true);
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        state.RefusedAtCommit["K4"] = "product:duplicate_sku";
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\n\"K1\"x,1.00\nK2,2.00\nK3,3.00\nK4,4.00\n");

        state.RollbackAfterEnlistedCheckpointOnChunk = 2;
        var act = () => _ConfirmInlineAsync(pipeline, staged);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Rolled back chunk*");

        var mid = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        mid.Items.Select(static r => r.RowNumber).Should().Equal(2);

        state.RollbackAfterEnlistedCheckpointOnChunk = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(10), AbortToken);
        var finished = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        finished.Status.Should().Be(TabularImportStatus.Completed);
        finished.Progress.CommittedInvalidCount.Should().Be(2);
        var results = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        results.Items.Select(static r => r.RowNumber).Should().Equal(2, 5);
    }

    [Fact]
    public async Task should_complete_when_the_handler_records_checkpoints_through_the_unit_receiver()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, enlistInUnitOfWork: true);
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        state.RecordThroughUnitReceiver = true;
        state.RefusedAtCommit["V2"] = "product:duplicate_sku";
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nV1,1.00\nV2,2.00\nV3,3.00\n");

        var confirmed = await _ConfirmInlineAsync(pipeline, staged);

        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.Progress.CommittedNewCount.Should().Be(2);
        var results = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        results.Items.Select(static r => r.RowNumber).Should().Equal(3);
    }

    [Fact]
    public async Task should_stop_a_worker_whose_successor_stored_the_same_chunk()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 1);
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nT1,1.00\nT2,2.00\n");

        // The first worker loses its lease between its domain write and its checkpoint. The second one stores the same
        // chunk and then crashes, so the run stands exactly where the first worker left off.
        state.AfterDomainWrite = async chunkNumber =>
        {
            if (chunkNumber == 1)
            {
                await Fixture.AdvanceStoreClockAsync(
                    staged.TenantId,
                    staged.ImportId,
                    TimeSpan.FromMinutes(10),
                    AbortToken
                );
                state.FailOnChunkNumber = 3;
                var takeover = async () => await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
                await takeover.Should().ThrowAsync<InvalidOperationException>();
            }
        };

        var act = () => _ConfirmInlineAsync(pipeline, staged);

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);
        state.CommittedSkus.Should().Equal("T1", "T1");
    }

    [Fact]
    public async Task should_store_more_row_results_than_one_command_holds()
    {
        var (sp, _, _) = await _CreateHostAsync(chunkSize: 2_000);
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var csv = new StringBuilder("sku,price\n");
        for (var i = 1; i <= 1_001; i++)
        {
            csv.Append(CultureInfo.InvariantCulture, $"B{i},bad\n");
        }

        var staged = await _StageAndPreviewAsync(pipeline, csv.ToString());
        await _ConfirmInlineAsync(pipeline, staged);

        var page = await inspector.ListRowResultsAsync(
            staged.ImportId,
            new TabularImportRowResultQuery { AfterRowNumber = 2, PageSize = 1_000 },
            AbortToken
        );
        page.HasMore.Should().BeFalse();
        page.Items.Select(static r => r.RowNumber).Should().Equal(Enumerable.Range(3, 1_000));
    }

    [Fact]
    public async Task should_persist_lenient_quote_mode_across_stage_preview_and_confirm()
    {
        var (sp, _, state) = await _CreateHostAsync();
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\n12\" PIPE,5.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "lenient.csv",
                Content = ms,
                QuoteMode = TabularQuoteMode.Lenient,
            },
            AbortToken
        );

        var preview = await pipeline.PreviewAsync(
            staged.ImportId,
            new TabularImportPreviewRequest { IncludeCellValues = true },
            AbortToken
        );
        preview.Errors.Should().BeEmpty();
        preview.SampleRows.Should().ContainSingle();
        preview.SampleRows[0].RowNumber.Should().Be(2);
        preview.SampleRows[0].Key.Should().Be("12\" PIPE");

        var confirmed = await _ConfirmInlineAsync(pipeline, staged);
        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.Progress.CommittedNewCount.Should().Be(1);
        confirmed.Run.Progress.LastCommittedRow.Should().Be(2);
        state.CommittedSkus.Should().Equal("12\" PIPE");
    }

    [Fact]
    public async Task should_lock_run_row_across_enlisted_confirm_and_checkpoint_units()
    {
        var (sp, _, _) = await _CreateHostAsync(leaseDuration: TimeSpan.FromMinutes(2));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var store = sp.GetRequiredService<ITabularImportStore>();
        var unitOfWorkFactory = sp.GetRequiredService<IUnitOfWorkFactory>();

        // 1. Enlisted TryBeginConfirmAsync holds row lock and reflects read-your-own-writes inside the unit.
        var staged1 = await _StageAndPreviewAsync(pipeline, "sku,price\nL1,1.00\n");
        var key1 = new TabularImportRunKey(staged1.TenantId, staged1.ImportId);

        await using (var conn1 = Fixture.CreateConnection())
        {
            if (conn1 is not null)
            {
                await conn1.OpenAsync(AbortToken);
            }

            Task<TabularConfirmTransitionResult>? concurrentConfirmTask = null;
            Task<bool>? concurrentCancelTask = null;

            await Fixture.RunOwnedAsync(
                unitOfWorkFactory,
                conn1,
                async unit1 =>
                {
                    var first = await store.TryBeginConfirmAsync(
                        unit1,
                        key1,
                        staged1.ContentSha256,
                        TabularConfirmMode.Job,
                        allowInvalidRows: false,
                        cancellationToken: AbortToken
                    );
                    first.NewlyConfirmed.Should().BeTrue();
                    first.Run.Status.Should().Be(TabularImportStatus.Confirming);

                    // Second call inside the same unit sees Confirming and returns NewlyConfirmed = false.
                    var sameUnitRepeat = await store.TryBeginConfirmAsync(
                        unit1,
                        key1,
                        staged1.ContentSha256,
                        TabularConfirmMode.Job,
                        allowInvalidRows: false,
                        cancellationToken: AbortToken
                    );
                    sameUnitRepeat.NewlyConfirmed.Should().BeFalse();

                    // Concurrent confirm and cancel must wait for unit1 to commit instead of racing it.
                    concurrentConfirmTask = store
                        .TryBeginConfirmAsync(
                            unitOfWork: null,
                            key1,
                            staged1.ContentSha256,
                            TabularConfirmMode.Job,
                            allowInvalidRows: false,
                            cancellationToken: AbortToken
                        )
                        .AsTask();
                    concurrentCancelTask = store.CancelAsync(key1, AbortToken).AsTask();
                },
                AbortToken
            );

            var concurrentConfirm = await concurrentConfirmTask!;
            concurrentConfirm.NewlyConfirmed.Should().BeFalse();
            (await concurrentCancelTask!).Should().BeFalse();
        }

        var afterConfirm = await inspector.GetAsync(staged1.ImportId, AbortToken);
        afterConfirm!.Status.Should().Be(TabularImportStatus.Confirming);

        // 2. Enlisted RecordChunkCheckpointAsync renews the lease inside the transaction so clock advance before
        // commit never crashes post-commit with TabularImportLeaseConflict.
        var lease = await store.AcquireConfirmLeaseAsync(key1, "worker-1", TimeSpan.FromMinutes(2), AbortToken);
        lease.Status.Should().Be(TabularConfirmLeaseStatus.Acquired);

        await using (var conn2 = Fixture.CreateConnection())
        {
            if (conn2 is not null)
            {
                await conn2.OpenAsync(AbortToken);
            }

            await Fixture.RunOwnedAsync(
                unitOfWorkFactory,
                conn2,
                async unit2 =>
                {
                    var checkpoint = new TabularImportCheckpoint
                    {
                        TenantId = key1.TenantId,
                        ImportId = key1.ImportId,
                        LeaseGeneration = lease.LeaseGeneration!.Value,
                        LastCommittedRow = 1,
                        DeltaNewCount = 1,
                        DeltaUpdateCount = 0,
                        DeltaSkipCount = 0,
                        DeltaInvalidCount = 0,
                    };

                    await store.RecordChunkCheckpointAsync(unit2, checkpoint, TimeSpan.FromMinutes(2), AbortToken);

                    // Only advance the in-memory fake clock while unit2 holds the row lock (relational AdvanceStoreClockAsync
                    // would block on the row lock held by unit2).
                    if (!Fixture.IsRelational)
                    {
                        await Fixture.AdvanceStoreClockAsync(
                            key1.TenantId,
                            key1.ImportId,
                            TimeSpan.FromMinutes(5),
                            AbortToken
                        );
                    }
                },
                AbortToken
            );
        }

        var afterCheckpoint = await inspector.GetAsync(staged1.ImportId, AbortToken);
        afterCheckpoint!.Progress.LastCommittedRow.Should().Be(1);
        afterCheckpoint.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_throw_lease_conflict_when_settling_a_missing_run()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var store = sp.GetRequiredService<ITabularImportStore>();
        var missingKey = new TabularImportRunKey(string.Empty, $"missing-{Guid.NewGuid():N}");

        var actComplete = () =>
            store.CompleteConfirmAsync(missingKey, leaseGeneration: 1, cancellationToken: AbortToken).AsTask();
        (await actComplete.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);

        var actFail = () =>
            store.FailConfirmAsync(missingKey, leaseGeneration: 1, "code", "message", AbortToken).AsTask();
        (await actFail.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);
    }

    [Fact]
    public async Task should_sanitize_and_truncate_failure_code_and_message_without_splitting_surrogates_or_leaking_nul()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nF1,1.00\n");
        var key = new TabularImportRunKey(staged.TenantId, staged.ImportId);

        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            key,
            staged.ContentSha256,
            TabularConfirmMode.Inline,
            allowInvalidRows: false,
            cancellationToken: AbortToken
        );
        var lease = await store.AcquireConfirmLeaseAsync(key, "worker-fail", TimeSpan.FromMinutes(2), AbortToken);

        // Surrogate pair straddling 128-char boundary after NUL removal, and straddling 1024-char raw boundary with NUL.
        var rawCode = "err\0" + new string('c', TabularImportFieldLimits.FailureCodeMaxLength - 4) + "\U0001F600tail";
        var rawMessage =
            "bad\0msg-" + new string('m', TabularImportFieldLimits.FailureMessageMaxLength - 9) + "\U0001F600tail";

        var failed = await store.FailConfirmAsync(key, lease.LeaseGeneration!.Value, rawCode, rawMessage, AbortToken);

        failed.Status.Should().Be(TabularImportStatus.Failed);
        failed.FailureCode.Should().NotBeNull();
        failed.FailureCode!.Length.Should().BeLessThanOrEqualTo(TabularImportFieldLimits.FailureCodeMaxLength);
        failed.FailureCode.Should().NotContain("\0");
        _HasUnpairedSurrogate(failed.FailureCode).Should().BeFalse();

        failed.FailureMessage.Should().NotBeNull();
        failed.FailureMessage!.Length.Should().BeLessThanOrEqualTo(TabularImportFieldLimits.FailureMessageMaxLength);
        failed.FailureMessage.Should().NotContain("\0");
        _HasUnpairedSurrogate(failed.FailureMessage).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_starve_newer_expired_runs_behind_batch_size_failing_blob_deletes()
    {
        var (sp, blobs, _) = await _CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var prefix = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var runA = await _StageAndPreviewAsync(pipeline, "sku,price\nP1,1.00\n", $"{prefix}-a-poison-1");
        var runB = await _StageAndPreviewAsync(pipeline, "sku,price\nP2,2.00\n", $"{prefix}-b-poison-2");
        var runC = await _StageAndPreviewAsync(pipeline, "sku,price\nP3,3.00\n", $"{prefix}-c-healthy");

        // Age A, B, C so all three are expired and A, B sort ahead of C.
        await Fixture.AdvanceStoreClockAsync(runA.TenantId, runA.ImportId, TimeSpan.FromMinutes(40), AbortToken);
        await Fixture.AdvanceStoreClockAsync(runB.TenantId, runB.ImportId, TimeSpan.FromMinutes(30), AbortToken);
        await Fixture.AdvanceStoreClockAsync(runC.TenantId, runC.ImportId, TimeSpan.FromMinutes(20), AbortToken);

        var poisonPaths = new HashSet<string>(StringComparer.Ordinal) { runA.StagedBlob.Path, runB.StagedBlob.Path };
        blobs.ShouldFailDelete = loc => poisonPaths.Contains(loc.Path);

        // Batch 1 claims the two earliest poison runs (A and B); both blob deletes fail.
        var sweep1 = await sweeper.SweepExpiredAsync(batchSize: 2, AbortToken);
        sweep1.ExpiredRuns.Should().Be(2);
        sweep1.DeletedBlobs.Should().Be(0);
        sweep1.FailedBlobDeletes.Should().Be(2);

        // Batch 2 must reach C instead of starving forever behind A and B.
        var sweep2 = await sweeper.SweepExpiredAsync(batchSize: 2, AbortToken);
        sweep2.ExpiredRuns.Should().Be(1);
        sweep2.DeletedBlobs.Should().Be(1);
        sweep2.FailedBlobDeletes.Should().Be(1);

        (await blobs.ExistsAsync(runC.StagedBlob, AbortToken)).Should().BeFalse();
        var persistedC = await inspector.GetAsync(runC.ImportId, AbortToken);
        persistedC!.Status.Should().Be(TabularImportStatus.Expired);
        persistedC.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_compare_owner_id_ordinally_and_validate_owner_id_filter()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nO1,1.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "owner.csv",
                Content = ms,
                OwnerId = "user-1",
            },
            AbortToken
        );

        var exact = await inspector.ListAsync(new TabularImportQuery { OwnerId = "user-1" }, AbortToken);
        exact.Items.Should().ContainSingle(r => r.ImportId == staged.ImportId);

        var differentCase = await inspector.ListAsync(new TabularImportQuery { OwnerId = "USER-1" }, AbortToken);
        differentCase.Items.Should().BeEmpty();

        var trailingSpace = () =>
            inspector.ListAsync(new TabularImportQuery { OwnerId = "user-1 " }, AbortToken).AsTask();
        await trailingSpace.Should().ThrowAsync<ArgumentException>();

        var nulOwner = () => inspector.ListAsync(new TabularImportQuery { OwnerId = "a\0b" }, AbortToken).AsTask();
        await nulOwner.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_reject_invalid_duplicate_and_non_portable_checkpoint_row_results()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nR1,1.00\nR2,2.00\nR3,3.00\nR4,4.00\n");
        var key = new TabularImportRunKey(staged.TenantId, staged.ImportId);

        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            key,
            staged.ContentSha256,
            TabularConfirmMode.Inline,
            allowInvalidRows: true,
            cancellationToken: AbortToken
        );
        var lease = await store.AcquireConfirmLeaseAsync(key, "worker-results", TimeSpan.FromMinutes(2), AbortToken);
        var gen = lease.LeaseGeneration!.Value;

        TabularImportCheckpoint makeCheckpoint(int lastRow, IReadOnlyList<TabularImportRowResult> results) =>
            new()
            {
                TenantId = key.TenantId,
                ImportId = key.ImportId,
                LeaseGeneration = gen,
                LastCommittedRow = lastRow,
                DeltaNewCount = 0,
                DeltaUpdateCount = 0,
                DeltaSkipCount = 0,
                DeltaInvalidCount = results.Count,
                RowResults = results,
            };

        // Non-Skip/Invalid outcome is refused.
        var badOutcome = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(2, [new TabularImportRowResult { RowNumber = 1, Outcome = TabularRowOutcome.New }]),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        await badOutcome.Should().ThrowAsync<ArgumentException>();

        // Duplicate RowNumber in the same checkpoint is refused.
        var dupInBatch = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(
                        2,
                        [
                            new TabularImportRowResult { RowNumber = 1, Outcome = TabularRowOutcome.Skip },
                            new TabularImportRowResult
                            {
                                RowNumber = 1,
                                Outcome = TabularRowOutcome.Invalid,
                                Code = "dup",
                            },
                        ]
                    ),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        await dupInBatch.Should().ThrowAsync<ArgumentException>();

        // Oversized, NUL, and unpaired-surrogate codes are refused on every provider.
        var longCode = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(
                        2,
                        [
                            new TabularImportRowResult
                            {
                                RowNumber = 1,
                                Outcome = TabularRowOutcome.Invalid,
                                Code = new string('c', TabularImportFieldLimits.RowResultCodeMaxLength + 1),
                            },
                        ]
                    ),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        await longCode.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var nulCode = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(
                        2,
                        [
                            new TabularImportRowResult
                            {
                                RowNumber = 1,
                                Outcome = TabularRowOutcome.Invalid,
                                Code = "bad\0code",
                            },
                        ]
                    ),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        await nulCode.Should().ThrowAsync<ArgumentException>();

        var surrogateCode = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(
                        2,
                        [
                            new TabularImportRowResult
                            {
                                RowNumber = 1,
                                Outcome = TabularRowOutcome.Invalid,
                                Code = "bad\uD800code",
                            },
                        ]
                    ),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        await surrogateCode.Should().ThrowAsync<ArgumentException>();

        // Valid chunk 1 commits row 2 result cleanly.
        await store.RecordChunkCheckpointAsync(
            unitOfWork: null,
            makeCheckpoint(
                2,
                [
                    new TabularImportRowResult
                    {
                        RowNumber = 2,
                        Outcome = TabularRowOutcome.Invalid,
                        Code = "item:bad",
                    },
                ]
            ),
            TimeSpan.FromMinutes(2),
            AbortToken
        );

        // Chunk 2 attempting to record a RowNumber already committed (row 2 or row 1 <= LastCommittedRow) is refused.
        var dupAcrossChunks = () =>
            store
                .RecordChunkCheckpointAsync(
                    unitOfWork: null,
                    makeCheckpoint(
                        4,
                        [
                            new TabularImportRowResult
                            {
                                RowNumber = 2,
                                Outcome = TabularRowOutcome.Skip,
                                Code = "item:dup",
                            },
                        ]
                    ),
                    TimeSpan.FromMinutes(2),
                    AbortToken
                )
                .AsTask();
        (await dupAcrossChunks.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);

        var rowResults = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        rowResults
            .Items.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    Outcome = TabularRowOutcome.Invalid,
                    Code = "item:bad",
                }
            );
    }

    [Fact]
    public async Task should_reject_settling_a_lease_into_the_opposite_terminal_state_while_allowing_same_state_retry()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();

        // Run A: settle as Failed, retry FailConfirmAsync idempotently, then refuse CompleteConfirmAsync.
        var runA = await _StageAndPreviewAsync(pipeline, "sku,price\nA1,1.00\n");
        var keyA = new TabularImportRunKey(runA.TenantId, runA.ImportId);
        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            keyA,
            runA.ContentSha256,
            TabularConfirmMode.Inline,
            allowInvalidRows: false,
            cancellationToken: AbortToken
        );
        var leaseA = await store.AcquireConfirmLeaseAsync(keyA, "worker-a", TimeSpan.FromMinutes(2), AbortToken);
        var genA = leaseA.LeaseGeneration!.Value;

        var failedA = await store.FailConfirmAsync(keyA, genA, "err:code", "boom", AbortToken);
        failedA.Status.Should().Be(TabularImportStatus.Failed);

        var retriedFailA = await store.FailConfirmAsync(keyA, genA, "err:code", "boom", AbortToken);
        retriedFailA.Status.Should().Be(TabularImportStatus.Failed);

        var completeAfterFail = () => store.CompleteConfirmAsync(keyA, genA, cancellationToken: AbortToken).AsTask();
        (await completeAfterFail.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);

        // Run B: settle as Completed, retry CompleteConfirmAsync idempotently, then refuse FailConfirmAsync.
        var runB = await _StageAndPreviewAsync(pipeline, "sku,price\nB1,1.00\n");
        var keyB = new TabularImportRunKey(runB.TenantId, runB.ImportId);
        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            keyB,
            runB.ContentSha256,
            TabularConfirmMode.Inline,
            allowInvalidRows: false,
            cancellationToken: AbortToken
        );
        var leaseB = await store.AcquireConfirmLeaseAsync(keyB, "worker-b", TimeSpan.FromMinutes(2), AbortToken);
        var genB = leaseB.LeaseGeneration!.Value;

        var completedB = await store.CompleteConfirmAsync(keyB, genB, cancellationToken: AbortToken);
        completedB.Status.Should().Be(TabularImportStatus.Completed);

        var retriedCompleteB = await store.CompleteConfirmAsync(keyB, genB, cancellationToken: AbortToken);
        retriedCompleteB.Status.Should().Be(TabularImportStatus.Completed);

        var failAfterComplete = () => store.FailConfirmAsync(keyB, genB, "err:code", "boom", AbortToken).AsTask();
        (await failAfterComplete.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportLeaseConflict);
    }

    [Fact]
    public async Task should_refuse_cancel_after_preview_ttl_has_elapsed()
    {
        var (sp, _, _) = await _CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();

        await using var stagedStream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nS1,1.00\n"));
        var stagedOnly = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "staged-only.csv",
                Content = stagedStream,
            },
            AbortToken
        );
        var previewed = await _StageAndPreviewAsync(pipeline, "sku,price\nP1,1.00\n");

        await Fixture.AdvanceStoreClockAsync(
            stagedOnly.TenantId,
            stagedOnly.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );
        await Fixture.AdvanceStoreClockAsync(
            previewed.TenantId,
            previewed.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );

        (await pipeline.CancelAsync(stagedOnly.ImportId, AbortToken)).Should().BeFalse();
        (await pipeline.CancelAsync(previewed.ImportId, AbortToken)).Should().BeFalse();

        (await inspector.GetAsync(stagedOnly.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Staged);
        (await inspector.GetAsync(previewed.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Previewed);

        var sweep = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep.ExpiredRuns.Should().BeGreaterThanOrEqualTo(2);

        (await inspector.GetAsync(stagedOnly.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Expired);
        (await inspector.GetAsync(previewed.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Expired);
    }

    [Fact]
    public async Task should_expire_staged_run_without_redeleting_blob_when_blob_already_marked_deleted()
    {
        var (sp, blobs, _) = await _CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var provider = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nB1,1.00\n");
        var key = new TabularImportRunKey(staged.TenantId, staged.ImportId);
        await store.MarkBlobDeletedAsync(key, AbortToken);
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(20), AbortToken);

        var deleteAttempted = false;
        blobs.ShouldFailDelete = loc =>
        {
            if (string.Equals(loc.Path, staged.StagedBlob.Path, StringComparison.Ordinal))
            {
                deleteAttempted = true;
            }

            return true;
        };

        var sweep = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);

        deleteAttempted.Should().BeFalse();
        sweep.ExpiredRuns.Should().BeGreaterThanOrEqualTo(1);
        sweep.DeletedBlobs.Should().Be(0);
        sweep.FailedBlobDeletes.Should().Be(0);

        var after = await inspector.GetAsync(staged.ImportId, AbortToken);
        after!.Status.Should().Be(TabularImportStatus.Expired);
        after.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_expired_run_in_preview_before_reading_staged_blob()
    {
        var (sp, blobs, _) = await _CreateHostAsync(previewTtl: TimeSpan.FromMinutes(10));
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nX1,1.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "expired-preview.csv",
                Content = ms,
            },
            AbortToken
        );

        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(20), AbortToken);

        // Remove the staged blob so opening it would throw TabularImportBlobMissing instead of TabularImportExpired.
        await blobs.DeleteAsync(staged.StagedBlob, AbortToken);

        var actExpired = () => pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken).AsTask();
        (await actExpired.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportExpired);

        // A Completed run past its preview TTL still fails with TabularImportInvalidState, not TabularImportExpired.
        var completed = await _StageAndPreviewAsync(pipeline, "sku,price\nC1,1.00\n");
        await _ConfirmInlineAsync(pipeline, completed);
        await Fixture.AdvanceStoreClockAsync(
            completed.TenantId,
            completed.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );

        var actCompleted = () => pipeline.PreviewAsync(completed.ImportId, cancellationToken: AbortToken).AsTask();
        (await actCompleted.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportInvalidState);
    }

    [Fact]
    public async Task should_persist_multi_issue_column_row_results_across_preview_confirming_and_keyset_paging()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2);
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var store = sp.GetRequiredService<ITabularImportStore>();

        state.Existing["DUP-1"] = 10.00m;
        state.MultiRefusedAtCommit["REF-1"] = [("sku", "product:reserved_sku"), ("price", "product:price_out_of_band")];

        // Row 1 is the header; Row 2: invalid on BOTH sku and price; Row 3: Skip; Row 4: multi-issue refused at commit; Row 5: New.
        var staged = await _StageAndPreviewAsync(
            pipeline,
            "sku,price\n,not-a-price\nDUP-1,10.00\nREF-1,20.00\nOK-1,5.00\n"
        );

        // Previewed state exposes both issues on row 2 with their columns plus skipped row 3.
        var previewedResults = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        previewedResults
            .Items.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "sku",
                    Code = "product:sku_required",
                },
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 1,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = "product:invalid_price",
                },
                new TabularImportRowResult
                {
                    RowNumber = 3,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Skip,
                }
            );

        // Re-preview replaces preview row results cleanly without duplicating issues.
        state.Existing.Remove("DUP-1");
        var repreview = await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        repreview.Run.Progress.PreviewInvalidCount.Should().Be(1);
        repreview.Run.Progress.PreviewSkipCount.Should().Be(0);
        var afterRepreview = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        afterRepreview.Items.Should().HaveCount(2);

        // Transition to Confirming (before execution starts): preview row results remain readable.
        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            new TabularImportRunKey(staged.TenantId, staged.ImportId),
            staged.ContentSha256,
            TabularConfirmMode.Job,
            allowInvalidRows: true,
            cancellationToken: AbortToken
        );
        var whileConfirming = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        whileConfirming.Items.Should().HaveCount(2);

        // Execute confirm: row 2 (2 validation issues) and row 4 (2 commit reports) each count ONCE in CommittedInvalidCount.
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.Progress.CommittedInvalidCount.Should().Be(2);
        completed.Progress.CommittedNewCount.Should().Be(2);

        // Keyset pagination with PageSize = 1 using (AfterRowNumber, AfterIssueIndex) walks all 4 issues without loss.
        var paged = new List<TabularImportRowResult>();
        var afterRow = 0;
        int? afterIssue = null;
        while (true)
        {
            var page = await inspector.ListRowResultsAsync(
                staged.ImportId,
                new TabularImportRowResultQuery
                {
                    PageSize = 1,
                    AfterRowNumber = afterRow,
                    AfterIssueIndex = afterIssue,
                },
                AbortToken
            );
            paged.AddRange(page.Items);
            if (!page.HasMore)
            {
                break;
            }

            var last = page.Items[^1];
            afterRow = last.RowNumber;
            afterIssue = last.IssueIndex;
        }

        paged
            .Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "sku",
                    Code = "product:sku_required",
                },
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 1,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = "product:invalid_price",
                },
                new TabularImportRowResult
                {
                    RowNumber = 4,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "sku",
                    Code = "product:reserved_sku",
                },
                new TabularImportRowResult
                {
                    RowNumber = 4,
                    IssueIndex = 1,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = "product:price_out_of_band",
                }
            );
    }

    [Fact]
    public async Task should_persist_confirmed_by_and_metadata_and_preserve_them_across_idempotent_reconfirm()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nM1,1.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "meta.csv",
                OwnerId = "uploader-a",
                Content = ms,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["actor_role"] = "approver",
            ["correlation_id"] = "req-123",
        };
        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
                ConfirmedBy = "approver-b",
                Metadata = metadata,
            },
            AbortToken
        );

        // Mutating caller dictionary after ConfirmAsync must not mutate stored run metadata.
        metadata["actor_role"] = "tampered";

        confirmed.Run.OwnerId.Should().Be("uploader-a");
        confirmed.Run.ConfirmedBy.Should().Be("approver-b");
        confirmed.Run.Metadata.Should().NotBeNull();
        confirmed.Run.Metadata!["actor_role"].Should().Be("approver");
        confirmed.Run.Metadata["correlation_id"].Should().Be("req-123");

        // Idempotent re-confirm does not overwrite ConfirmedBy or Metadata.
        var reconfirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
                ConfirmedBy = "other-user",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["actor_role"] = "other" },
            },
            AbortToken
        );
        reconfirmed.NewlyConfirmed.Should().BeFalse();
        reconfirmed.Run.ConfirmedBy.Should().Be("approver-b");
        reconfirmed.Run.Metadata!["actor_role"].Should().Be("approver");

        var persisted = await inspector.GetAsync(staged.ImportId, AbortToken);
        persisted!.ConfirmedBy.Should().Be("approver-b");
        persisted.Metadata!["actor_role"].Should().Be("approver");
        persisted.Metadata["correlation_id"].Should().Be("req-123");

        // Invalid ConfirmedBy and Metadata are rejected before transitioning state.
        var badRun = await _StageAndPreviewAsync(pipeline, "sku,price\nM2,2.00\n");
        var actBadConfirmer = () =>
            pipeline
                .ConfirmAsync(
                    badRun.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = badRun.ContentSha256,
                        ConfirmedBy = " bad ",
                    },
                    AbortToken
                )
                .AsTask();
        await actBadConfirmer.Should().ThrowAsync<ArgumentException>();

        var tooManyMeta = Enumerable
            .Range(0, TabularImportFieldLimits.MetadataMaxEntries + 1)
            .ToDictionary(static i => $"k{i}", static i => $"v{i}", StringComparer.Ordinal);
        var actTooManyMeta = () =>
            pipeline
                .ConfirmAsync(
                    badRun.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = badRun.ContentSha256,
                        Metadata = tooManyMeta,
                    },
                    AbortToken
                )
                .AsTask();
        await actTooManyMeta.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_filter_list_async_by_content_sha256_case_insensitively_and_reject_invalid_digests()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var provider = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();

        var tenantA = $"sha-a-{Guid.NewGuid():N}";
        var tenantB = $"sha-b-{Guid.NewGuid():N}";

        TabularImportRun firstMatch;
        TabularImportRun secondMatch;
        TabularImportRun differentFile;

        using (currentTenant.Change(tenantA))
        {
            firstMatch = await _StageAndPreviewAsync(pipeline, "sku,price\nSAME-1,10.00\n");
            secondMatch = await _StageAndPreviewAsync(pipeline, "sku,price\nSAME-1,10.00\n");
            differentFile = await _StageAndPreviewAsync(pipeline, "sku,price\nDIFF-1,99.00\n");
        }

        using (currentTenant.Change(tenantB))
        {
            _ = await _StageAndPreviewAsync(pipeline, "sku,price\nSAME-1,10.00\n");
        }

        using (currentTenant.Change(tenantA))
        {
            var lower = await inspector.ListAsync(
                new TabularImportQuery { ImportType = "catalog.products", ContentSha256 = firstMatch.ContentSha256 },
                AbortToken
            );
            lower
                .Items.Select(static r => r.ImportId)
                .Should()
                .BeEquivalentTo([firstMatch.ImportId, secondMatch.ImportId]);

            var upper = await inspector.ListAsync(
                new TabularImportQuery
                {
                    ImportType = "catalog.products",
                    ContentSha256 = firstMatch.ContentSha256.ToUpperInvariant(),
                },
                AbortToken
            );
            upper
                .Items.Select(static r => r.ImportId)
                .Should()
                .BeEquivalentTo([firstMatch.ImportId, secondMatch.ImportId]);

            var other = await inspector.ListAsync(
                new TabularImportQuery { ContentSha256 = differentFile.ContentSha256 },
                AbortToken
            );
            other.Items.Select(static r => r.ImportId).Should().Equal(differentFile.ImportId);

            var absent = await inspector.ListAsync(
                new TabularImportQuery { ContentSha256 = new string('f', 64) },
                AbortToken
            );
            absent.Items.Should().BeEmpty();

            var badSha = () =>
                inspector.ListAsync(new TabularImportQuery { ContentSha256 = "not-a-sha256" }, AbortToken).AsTask();
            await badSha.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task should_sweep_stalled_unleased_confirming_runs_past_timeout_while_preserving_active_leased_runs()
    {
        var skewedClock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var (sp, blobs, _) = await _CreateHostAsync(
            leaseDuration: TimeSpan.FromMinutes(10),
            configureOptions: o =>
            {
                o.StalledConfirmTimeout = TimeSpan.FromHours(1);
                o.Retention.Window = TimeSpan.FromDays(1);
            },
            configureServices: services =>
            {
                if (Fixture.IsRelational)
                {
                    services.AddSingleton<TimeProvider>(skewedClock);
                }
            }
        );
        await using var provider = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<ITabularImportStore>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var retention = sp.GetRequiredService<ITabularImportRetention>();

        async Task<TabularImportRun> beginConfirmAsync(string csv)
        {
            var run = await _StageAndPreviewAsync(pipeline, csv);
            var key = new TabularImportRunKey(run.TenantId, run.ImportId);
            await store.TryBeginConfirmAsync(
                unitOfWork: null,
                key,
                run.ContentSha256,
                TabularConfirmMode.Job,
                allowInvalidRows: false,
                cancellationToken: AbortToken
            );
            return run;
        }

        // 1. Never leased (Idle), 2. Released without resuming (Released), 3. Active lease expired past timeout.
        var idleStalled = await beginConfirmAsync("sku,price\nS1,1.00\n");

        var releasedStalled = await beginConfirmAsync("sku,price\nS2,2.00\n");
        var releasedKey = new TabularImportRunKey(releasedStalled.TenantId, releasedStalled.ImportId);
        var releasedLease = await store.AcquireConfirmLeaseAsync(
            releasedKey,
            "worker-rel",
            TimeSpan.FromMinutes(10),
            AbortToken
        );
        await store.ReleaseConfirmLeaseAsync(releasedKey, releasedLease.LeaseGeneration!.Value, AbortToken);

        var expiredLeaseStalled = await beginConfirmAsync("sku,price\nS3,3.00\n");
        var expiredLeaseKey = new TabularImportRunKey(expiredLeaseStalled.TenantId, expiredLeaseStalled.ImportId);
        _ = await store.AcquireConfirmLeaseAsync(expiredLeaseKey, "worker-dead", TimeSpan.FromMinutes(10), AbortToken);

        // Age the three stalled runs by 2 hours (past 10m lease + 1h StalledConfirmTimeout).
        if (Fixture.IsRelational)
        {
            await Fixture.AdvanceStoreClockAsync(
                expiredLeaseStalled.TenantId,
                expiredLeaseStalled.ImportId,
                TimeSpan.FromHours(2),
                AbortToken
            );
            await Fixture.AgeRunsUpdatedAtAsync(
                [
                    (idleStalled.TenantId, idleStalled.ImportId),
                    (releasedStalled.TenantId, releasedStalled.ImportId),
                    (expiredLeaseStalled.TenantId, expiredLeaseStalled.ImportId),
                ],
                TimeSpan.FromHours(2),
                AbortToken
            );
        }
        else
        {
            await Fixture.AdvanceStoreClockAsync(
                idleStalled.TenantId,
                idleStalled.ImportId,
                TimeSpan.FromHours(2),
                AbortToken
            );
        }

        // 4. Lease expired only 10m ago (within the 1h StalledConfirmTimeout grace window).
        var expiredWithinGrace = await beginConfirmAsync("sku,price\nS4,4.00\n");
        var graceKey = new TabularImportRunKey(expiredWithinGrace.TenantId, expiredWithinGrace.ImportId);
        _ = await store.AcquireConfirmLeaseAsync(graceKey, "worker-grace", TimeSpan.FromMinutes(10), AbortToken);
        await Fixture.AdvanceStoreClockAsync(
            expiredWithinGrace.TenantId,
            expiredWithinGrace.ImportId,
            TimeSpan.FromMinutes(20),
            AbortToken
        );

        // 5. Actively leased live worker (must remain untouched even if UpdatedAt is old).
        var activelyLeased = await beginConfirmAsync("sku,price\nS5,5.00\n");
        var activeKey = new TabularImportRunKey(activelyLeased.TenantId, activelyLeased.ImportId);
        _ = await store.AcquireConfirmLeaseAsync(activeKey, "worker-live", TimeSpan.FromMinutes(10), AbortToken);
        if (Fixture.IsRelational)
        {
            await Fixture.AgeRunsUpdatedAtAsync(
                [(activelyLeased.TenantId, activelyLeased.ImportId)],
                TimeSpan.FromHours(5),
                AbortToken
            );
        }

        // With StalledConfirmTimeout disabled (null), the store must not touch any Confirming run.
        var disabledClaim = await store.ClaimExpiredForSweepAsync(
            batchSize: 50,
            includeCompleted: false,
            stalledConfirmTimeout: null,
            cancellationToken: AbortToken
        );
        disabledClaim.ExpiredRuns.Should().Be(0);
        disabledClaim.Candidates.Should().BeEmpty();

        // Sweep with StalledConfirmTimeout enabled transitions only the 3 stalled unleased runs and deletes their blobs.
        var sweep = await sweeper.SweepExpiredAsync(batchSize: 50, AbortToken);
        sweep.ExpiredRuns.Should().Be(3);
        sweep.DeletedBlobs.Should().Be(3);
        sweep.FailedBlobDeletes.Should().Be(0);

        foreach (var stalled in new[] { idleStalled, releasedStalled, expiredLeaseStalled })
        {
            var persisted = await inspector.GetAsync(stalled.ImportId, AbortToken);
            persisted!.Status.Should().Be(TabularImportStatus.Expired);
            persisted.BlobDeleted.Should().BeTrue();
            (await blobs.ExistsAsync(stalled.StagedBlob, AbortToken)).Should().BeFalse();
        }

        foreach (var kept in new[] { expiredWithinGrace, activelyLeased })
        {
            var persisted = await inspector.GetAsync(kept.ImportId, AbortToken);
            persisted!.Status.Should().Be(TabularImportStatus.Confirming);
            persisted.BlobDeleted.Should().BeFalse();
            (await blobs.ExistsAsync(kept.StagedBlob, AbortToken)).Should().BeTrue();
        }

        // Retention can later purge the abandoned expired-lease run (proving LeaseState moved off Active).
        await Fixture.AgeRunsUpdatedAtAsync(
            [(expiredLeaseStalled.TenantId, expiredLeaseStalled.ImportId)],
            TimeSpan.FromDays(2),
            AbortToken
        );
        var purge = await retention.PurgeAsync(AbortToken);
        purge.DeletedRuns.Should().BeGreaterThanOrEqualTo(1);
        (await inspector.GetAsync(expiredLeaseStalled.ImportId, AbortToken)).Should().BeNull();
    }

    private static bool _HasUnpairedSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<TabularImportRun> _StageAndPreviewAsync(
        ITabularImportPipeline pipeline,
        string csv,
        string? importId = null
    )
    {
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportId = importId,
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "rows.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        return staged;
    }

    private async Task<TabularImportConfirmResult> _ConfirmInlineAsync(
        ITabularImportPipeline pipeline,
        TabularImportRun staged
    ) =>
        await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
                AllowInvalidRows = true,
            },
            AbortToken
        );

    protected Task<(
        ServiceProvider Provider,
        InMemoryTestBlobStorage Blobs,
        TestProductHandlerState State
    )> CreateHostAsync(
        int chunkSize = 100,
        TimeSpan? previewTtl = null,
        TimeSpan? leaseDuration = null,
        bool enlistInUnitOfWork = false,
        Action<TabularImportsOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null
    ) =>
        _CreateHostAsync(chunkSize, previewTtl, leaseDuration, enlistInUnitOfWork, configureOptions, configureServices);

    private async Task<(
        ServiceProvider Provider,
        InMemoryTestBlobStorage Blobs,
        TestProductHandlerState State
    )> _CreateHostAsync(
        int chunkSize = 100,
        TimeSpan? previewTtl = null,
        TimeSpan? leaseDuration = null,
        bool enlistInUnitOfWork = false,
        Action<TabularImportsOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null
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
            tabular.ConfigureOptions(options =>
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

                configureOptions?.Invoke(options);
            });
            tabular.AddImportHandler<TestProductImportHandler, TestProductRow>("catalog.products");
        });

        configureServices?.Invoke(services);

        var sp = services.BuildServiceProvider();

        // Provision schema contributions for relational providers.
        var contributions = sp.GetServices<SchemaContribution>().ToArray();
        if (contributions.Length > 0)
        {
            await new SchemaRunner(contributions).ApplyAsync(AbortToken);
        }

        await Fixture.ResetAsync(AbortToken);

        return (sp, blobs, state);
    }

    [Fact]
    public async Task should_sweep_staged_blob_of_failed_run_promptly()
    {
        var (sp, blobs, _) = await _CreateHostAsync(configureOptions: static options =>
            options.DeleteStagedBlobOnComplete = false
        );
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var store = sp.GetRequiredService<ITabularImportStore>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nFAIL-1,10.00\n");
        var key = new TabularImportRunKey(staged.TenantId, staged.ImportId);

        await store.TryBeginConfirmAsync(
            unitOfWork: null,
            key,
            staged.ContentSha256,
            TabularConfirmMode.Inline,
            allowInvalidRows: false,
            cancellationToken: AbortToken
        );
        var lease = await store.AcquireConfirmLeaseAsync(key, "worker-fail", TimeSpan.FromMinutes(2), AbortToken);
        var failed = await store.FailConfirmAsync(
            key,
            lease.LeaseGeneration!.Value,
            TabularErrors.Codes.TabularInvalidEncoding,
            "Simulated terminal failure",
            AbortToken
        );
        failed.Status.Should().Be(TabularImportStatus.Failed);
        failed.BlobDeleted.Should().BeFalse();
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        // Sweeping promptly deletes the staged PII blob of the Failed run without waiting for preview TTL or retention.
        var sweep = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep.ExpiredRuns.Should().Be(0);
        sweep.DeletedBlobs.Should().Be(1);
        sweep.FailedBlobDeletes.Should().Be(0);

        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();
        var persisted = await inspector.GetAsync(staged.ImportId, AbortToken);
        persisted!.Status.Should().Be(TabularImportStatus.Failed);
        persisted.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_run_on_completing_hook_inside_complete_confirm_transaction_across_providers()
    {
        var hookState = new ConformanceCompletingHookState { FailFirst = true };
        var (sp, _, _) = await _CreateHostAsync(configureServices: services =>
        {
            services.AddSingleton(hookState);
            services.AddScoped<ITabularImportExecutionHook, ConformanceCompletingHook>();
        });
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        var staged = await _StageAndPreviewAsync(pipeline, "sku,price\nHOOK-1,5.00\n");

        // First attempt throws inside OnCompletingAsync -> Completed transition rolls back and run stays Confirming.
        var actFirst = () => _ConfirmInlineAsync(pipeline, staged);
        await actFirst
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Simulated conformance OnCompleting failure*");

        var afterRollback = await inspector.GetAsync(staged.ImportId, AbortToken);
        afterRollback!.Status.Should().Be(TabularImportStatus.Confirming);
        afterRollback.CompletedAt.Should().BeNull();
        hookState.CommittedRuns.Should().BeEmpty();
        hookState.PostCommitRuns.Should().BeEmpty();

        // Retry runs OnCompletingAsync inside the active transaction, commits both atomically, then runs OnCompletedAsync.
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.CompletedAt.Should().NotBeNull();
        hookState.ObservedActiveUnit.Should().BeTrue();
        if (Fixture.IsRelational)
        {
            hookState.ObservedRelationalResource.Should().BeTrue();
            hookState.ObservedConnectionBinding.Should().BeTrue();
            hookState.ObservedTransactionRollbackOnFail.Should().BeTrue();
            hookState.ObservedCommittedAuditRow.Should().BeTrue();
        }

        hookState.CommittedRuns.Should().Equal(staged.ImportId);
        hookState.PostCommitRuns.Should().Equal(staged.ImportId);
    }

    private sealed class ConformanceCompletingHookState
    {
        public bool FailFirst { get; set; }
        public bool ObservedActiveUnit { get; set; }
        public bool ObservedRelationalResource { get; set; }
        public bool ObservedConnectionBinding { get; set; }
        public bool ObservedTransactionRollbackOnFail { get; set; }
        public bool ObservedCommittedAuditRow { get; set; }
        public List<string> CommittedRuns { get; } = [];
        public List<string> PostCommitRuns { get; } = [];
    }

    private sealed class ConformanceCompletingHook(ConformanceCompletingHookState state) : ITabularImportExecutionHook
    {
        public async ValueTask OnCompletingAsync(
            IUnitOfWork unitOfWork,
            TabularImportRun completingRun,
            CancellationToken cancellationToken
        )
        {
            state.ObservedActiveUnit = unitOfWork.State == UnitOfWorkState.Active;
            state.ObservedRelationalResource = unitOfWork.Resource is IRelationalUnitOfWorkResource;

            unitOfWork.OnCompleted(() =>
            {
                state.CommittedRuns.Add(completingRun.ImportId);
                return ValueTask.CompletedTask;
            });

            if (unitOfWork.Resource is IRelationalUnitOfWorkResource relational)
            {
                state.ObservedConnectionBinding = ReferenceEquals(
                    HeadlessDbConnectionUnitOfWorkExtensions.UnitOfWork(relational.Connection),
                    unitOfWork
                );

                // Verify the hook shares the exact same open database transaction as CompleteConfirmAsync:
                // execute a real write inside the transaction and verify rollback on failure / commit on success.
                await using (var createCmd = relational.Connection.CreateCommand())
                {
                    createCmd.Transaction = relational.Transaction;
                    var isPostgres = relational.Connection.GetType().Name.Contains("Npgsql", StringComparison.Ordinal);
                    createCmd.CommandText = isPostgres
                        ? "CREATE TABLE IF NOT EXISTS tabular_completion_audit_test (import_id varchar(128) NOT NULL);"
                        : "IF OBJECT_ID(N'dbo.tabular_completion_audit_test', N'U') IS NULL CREATE TABLE dbo.tabular_completion_audit_test (import_id nvarchar(128) NOT NULL);";
                    await createCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var insertCmd = relational.Connection.CreateCommand())
                {
                    insertCmd.Transaction = relational.Transaction;
                    insertCmd.CommandText = "INSERT INTO tabular_completion_audit_test (import_id) VALUES (@id);";
                    var p = insertCmd.CreateParameter();
                    p.ParameterName = "@id";
                    p.Value = completingRun.ImportId;
                    insertCmd.Parameters.Add(p);
                    await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (!state.FailFirst)
                {
                    // On retry after rollback, only this attempt's row must exist (not 2 rows from the rolled-back first attempt).
                    await using var countCmd = relational.Connection.CreateCommand();
                    countCmd.Transaction = relational.Transaction;
                    countCmd.CommandText = "SELECT COUNT(*) FROM tabular_completion_audit_test WHERE import_id = @id;";
                    var p = countCmd.CreateParameter();
                    p.ParameterName = "@id";
                    p.Value = completingRun.ImportId;
                    countCmd.Parameters.Add(p);
                    var count = Convert.ToInt32(
                        await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                        CultureInfo.InvariantCulture
                    );
                    state.ObservedTransactionRollbackOnFail = count == 1;
                    state.ObservedCommittedAuditRow = count == 1;
                }
            }

            if (state.FailFirst)
            {
                state.FailFirst = false;
                throw new InvalidOperationException("Simulated conformance OnCompleting failure.");
            }
        }

        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken)
        {
            state.PostCommitRuns.Add(run.ImportId);
            return ValueTask.CompletedTask;
        }
    }

    protected sealed record TestProductRow(string Sku, decimal Price);

    protected sealed class TestProductHandlerState
    {
        public Dictionary<string, decimal> Existing { get; } = [with(StringComparer.Ordinal)];
        public ConcurrentQueue<string> CommittedSkus { get; } = new();
        public Dictionary<string, string> RefusedAtCommit { get; } = [with(StringComparer.Ordinal)];
        public Dictionary<string, IReadOnlyList<(string? Column, string Code)>> MultiRefusedAtCommit { get; } =
        [with(StringComparer.Ordinal)];
        public int? FailOnChunkNumber { get; set; }
        public int? RollbackAfterEnlistedCheckpointOnChunk { get; set; }
        public bool EnlistInUnitOfWork { get; init; }
        public bool RecordThroughUnitReceiver { get; set; }

        public Func<int, ValueTask>? AfterDomainWrite { get; set; }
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
            var errors = new List<TabularRowError>();

            if (string.IsNullOrWhiteSpace(sku))
            {
                errors.Add(
                    new TabularRowError
                    {
                        RowNumber = row.RowNumber,
                        Column = "sku",
                        Code = "product:sku_required",
                        Message = "SKU is required.",
                        RawValue = sku,
                    }
                );
            }

            if (!decimal.TryParse(priceRaw, NumberStyles.Number, culture, out var price) || price < 0)
            {
                errors.Add(
                    new TabularRowError
                    {
                        RowNumber = row.RowNumber,
                        Column = "price",
                        Code = "product:invalid_price",
                        Message = "Price must be a non-negative decimal.",
                        RawValue = priceRaw,
                    }
                );
            }

            if (errors.Count > 0)
            {
                return ValueTask.FromResult(TabularImportValidationResult<TestProductRow>.Invalid(errors));
            }

            return ValueTask.FromResult(
                TabularImportValidationResult<TestProductRow>.Valid(new TestProductRow(sku!, price), sku!)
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

            chunk.ClearReports();
            foreach (var row in chunk.Rows)
            {
                if (state.MultiRefusedAtCommit.TryGetValue(row.MatchKey, out var issues))
                {
                    foreach (var (column, code) in issues)
                    {
                        chunk.Report(row.RowNumber, TabularRowOutcome.Invalid, code, column);
                    }
                }
                else if (state.RefusedAtCommit.TryGetValue(row.MatchKey, out var code))
                {
                    chunk.Report(row.RowNumber, TabularRowOutcome.Invalid, code);
                }
            }

            if (state.EnlistInUnitOfWork)
            {
                await using var connection = state.Fixture.CreateConnection();
                if (connection is not null)
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                await state
                    .Fixture.RunOwnedAsync(
                        unitOfWorkFactory,
                        connection,
                        async unit =>
                        {
                            if (state.RecordThroughUnitReceiver)
                            {
                                await unit
                                    .Tabular.RecordChunkCheckpointAsync(chunk.Checkpoint, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await chunk.CommitCheckpointAsync(unit, cancellationToken).ConfigureAwait(false);
                            }

                            if (state.RollbackAfterEnlistedCheckpointOnChunk == chunkNumber)
                            {
                                await unit.RollbackAsync().ConfigureAwait(false);
                                throw new InvalidOperationException($"Rolled back chunk {chunkNumber}.");
                            }
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            foreach (
                var row in chunk.Rows.Where(row =>
                    !state.RefusedAtCommit.ContainsKey(row.MatchKey)
                    && !state.MultiRefusedAtCommit.ContainsKey(row.MatchKey)
                )
            )
            {
                state.CommittedSkus.Enqueue(row.MatchKey);
                state.Existing[row.MatchKey] = row.Value.Price;
            }

            if (state.AfterDomainWrite is { } afterDomainWrite)
            {
                await afterDomainWrite(chunkNumber).ConfigureAwait(false);
            }
        }
    }
}
