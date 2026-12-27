// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Blobs;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Tabular;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Tests;

public abstract partial class TabularImportConformanceTests<TFixture>
{
    [Fact]
    public async Task should_keep_terminal_runs_when_retention_window_is_null()
    {
        var (sp, _, _) = await _CreateHostAsync();
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var retention = sp.GetRequiredService<ITabularImportRetention>();
        var runner = sp.GetRequiredService<IRetentionRunner>();

        var run = await _CompleteRunAsync(pipeline, "sku,price\nSKU-1,10\n", "optin.csv");
        await Fixture.AgeRunsUpdatedAtAsync([(run.TenantId, run.ImportId)], TimeSpan.FromDays(60), AbortToken);

        var targets = await runner.ListTargetsAsync(AbortToken);
        targets
            .Should()
            .ContainSingle(static t =>
                string.Equals(t.Name, "tabular.imports", StringComparison.Ordinal) && !t.IsEnabled
            );

        var result = await retention.PurgeAsync(AbortToken);
        result.Should().Be(TabularImportRetentionResult.Empty);
        (await inspector.GetAsync(run.ImportId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_drain_expired_terminal_runs_in_bounded_batches_and_preserve_active_and_in_window_runs()
    {
        var skewedClock = new FakeTimeProvider(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var (sp, _, state) = await _CreateHostAsync(
            configureOptions: o =>
            {
                o.DeleteStagedBlobOnComplete = true;
                o.DefaultPreviewTtl = TimeSpan.FromDays(30);
                o.MaxPreviewTtl = TimeSpan.FromDays(30);
                o.Retention.Window = TimeSpan.FromDays(7);
                o.Retention.BatchSize = 2;
                o.Retention.MaxBatchesPerRun = 2;
            },
            configureServices: services =>
            {
                if (Fixture.IsRelational)
                {
                    services.AddSingleton<TimeProvider>(skewedClock);
                }
            }
        );
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var retention = sp.GetRequiredService<ITabularImportRetention>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();

        // Clear any aged terminal runs left by sibling tests sharing the relational fixture database.
        while ((await retention.PurgeAsync(AbortToken)).HasMore) { }

        var tenantId = $"ret-{Guid.NewGuid():N}";
        using var __ = currentTenant.Change(tenantId);

        state.RefusedAtCommit["BAD-SKU"] = "product:refused";

        // 5 old terminal runs (each with a refused row result in TabularImportRowResults)
        var oldRuns = new List<TabularImportRun>();
        for (var i = 0; i < 5; i++)
        {
            oldRuns.Add(await _CompleteRunAsync(pipeline, $"sku,price\nSKU-{i},10\nBAD-SKU,5\n", $"old-{i}.csv"));
        }

        // Active Staged and Previewed runs created BEFORE aging so even aged non-terminal runs must survive.
        await using var stagedStream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nSTAGED-1,10\n"));
        var activeStaged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "staged.csv",
                Content = stagedStream,
            },
            AbortToken
        );

        await using var previewStream = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nPREVIEW-1,10\n"));
        var activePreviewed = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = "previewed.csv",
                Content = previewStream,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(activePreviewed.ImportId, cancellationToken: AbortToken);

        await Fixture.AgeRunsUpdatedAtAsync(
            [
                .. oldRuns.Select(static r => (r.TenantId, r.ImportId)),
                (activeStaged.TenantId, activeStaged.ImportId),
                (activePreviewed.TenantId, activePreviewed.ImportId),
            ],
            TimeSpan.FromDays(10),
            AbortToken
        );

        // Fresh in-window completed run must survive (even under +30d skewed FakeTimeProvider on relational).
        var recentCompleted = await _CompleteRunAsync(pipeline, "sku,price\nRECENT-1,10\n", "recent.csv");

        // Pass 1: BatchSize=2, MaxBatchesPerRun=2 -> deletes 4 of 5 old runs, HasMore=true.
        var pass1 = await retention.PurgeAsync(AbortToken);
        pass1.DeletedRuns.Should().Be(4);
        pass1.DeletedRowResults.Should().Be(4);
        pass1.BatchesExecuted.Should().Be(2);
        pass1.HasMore.Should().BeTrue();
        pass1.FailedBlobDeletes.Should().Be(0);

        // Pass 2: deletes remaining 1 old run, HasMore=false.
        var pass2 = await retention.PurgeAsync(AbortToken);
        pass2.DeletedRuns.Should().Be(1);
        pass2.DeletedRowResults.Should().Be(1);
        pass2.BatchesExecuted.Should().Be(1);
        pass2.HasMore.Should().BeFalse();

        // All 5 old runs and their row results are gone; recent and active runs survive.
        foreach (var oldRun in oldRuns)
        {
            (await inspector.GetAsync(oldRun.ImportId, AbortToken)).Should().BeNull();
            (await inspector.ListRowResultsAsync(oldRun.ImportId, cancellationToken: AbortToken))
                .Items.Should()
                .BeEmpty();
        }

        (await inspector.GetAsync(recentCompleted.ImportId, AbortToken)).Should().NotBeNull();
        (await inspector.GetAsync(activeStaged.ImportId, AbortToken)).Should().NotBeNull();
        (await inspector.GetAsync(activePreviewed.ImportId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_switch_tenant_scope_for_blobs_preserve_failed_blob_runs_without_starving_ready_runs_and_recover()
    {
        var tenantBlobStorage = new TenantCheckingBlobStorage();
        var logSink = new CapturedLogProvider();

        var (sp, _, state) = await _CreateHostAsync(
            configureOptions: o =>
            {
                o.DeleteStagedBlobOnComplete = false;
                o.Retention.Window = TimeSpan.FromDays(7);
                o.Retention.BatchSize = 1;
                o.Retention.MaxBatchesPerRun = 5;
            },
            configureServices: services =>
            {
                services.AddSingleton<IBlobStorage>(spInner =>
                {
                    tenantBlobStorage.Bind(spInner.GetRequiredService<ICurrentTenant>());
                    return tenantBlobStorage;
                });
                services.AddLogging(logging => logging.AddProvider(logSink));
            }
        );
        await using var _ = sp;

        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var retention = sp.GetRequiredService<ITabularImportRetention>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();

        // Clear any aged terminal runs left by sibling tests sharing the relational fixture database.
        while ((await retention.PurgeAsync(AbortToken)).HasMore) { }

        var tenantA = $"tenant-a-{Guid.NewGuid():N}";
        var tenantB = $"tenant-b-{Guid.NewGuid():N}";

        state.RefusedAtCommit["BAD-1"] = "product:refused";

        // Run A in tenantA: blob still exists, will fail delete during pass 1.
        TabularImportRun runA;
        using (currentTenant.Change(tenantA))
        {
            runA = await _CompleteRunAsync(pipeline, "sku,price\nA-1,10\nBAD-1,5\n", "a-secret-file.csv");
        }

        // Run B in tenantB: blob succeeds during pass 1.
        TabularImportRun runB;
        using (currentTenant.Change(tenantB))
        {
            runB = await _CompleteRunAsync(pipeline, "sku,price\nB-1,20\nBAD-1,5\n", "b-ready-file.csv");
        }

        // Host-scoped run (TenantId == ""): blob delete must explicitly reset ambient tenant to null even when PurgeAsync
        // is invoked while another tenant is active.
        TabularImportRun runHost;
        using (currentTenant.Change(null))
        {
            runHost = await _CompleteRunAsync(pipeline, "sku,price\nH-1,30\nBAD-1,5\n", "host-file.csv");
        }

        await Fixture.AgeRunsUpdatedAtAsync(
            [(runA.TenantId, runA.ImportId), (runB.TenantId, runB.ImportId), (runHost.TenantId, runHost.ImportId)],
            TimeSpan.FromDays(14),
            AbortToken
        );

        // Fail blob deletes for tenantA only, and run PurgeAsync inside tenantA's ambient scope to verify host reset.
        tenantBlobStorage.FailTenantId = tenantA;

        TabularImportRetentionResult pass1;
        using (currentTenant.Change(tenantA))
        {
            pass1 = await retention.PurgeAsync(AbortToken);
        }

        pass1.DeletedRuns.Should().Be(2);
        pass1.DeletedRowResults.Should().Be(2);
        pass1.DeletedBlobs.Should().Be(2);
        pass1.FailedBlobDeletes.Should().Be(1);
        pass1.HasMore.Should().BeFalse();

        // Tenant context was switched accurately for tenantA, tenantB, AND explicitly reset to null for host run.
        tenantBlobStorage
            .ObservedDeleteTenants.Should()
            .Contain(tenantA)
            .And.Contain(tenantB)
            .And.Contain((string?)null);

        // Warning log is count-only and leaks zero blob paths, file names, or tenant IDs.
        var warnings = logSink
            .Warnings.Where(static w => w.Contains("retention skipped", StringComparison.OrdinalIgnoreCase))
            .ToList();
        warnings.Should().ContainSingle();
        warnings[0].Should().Contain("1");
        warnings[0].Should().NotContain(tenantA);
        warnings[0].Should().NotContain(runA.StagedBlob.Path);
        warnings[0].Should().NotContain(runA.StagedBlob.Container);
        warnings[0].Should().NotContain("a-secret-file.csv");

        using (currentTenant.Change(tenantA))
        {
            var survivedA = await inspector.GetAsync(runA.ImportId, AbortToken);
            survivedA.Should().NotBeNull();
            survivedA.BlobDeleted.Should().BeFalse();
            (await inspector.ListRowResultsAsync(runA.ImportId, cancellationToken: AbortToken))
                .Items.Should()
                .ContainSingle();
        }

        using (currentTenant.Change(tenantB))
        {
            (await inspector.GetAsync(runB.ImportId, AbortToken)).Should().BeNull();
            (await inspector.ListRowResultsAsync(runB.ImportId, cancellationToken: AbortToken))
                .Items.Should()
                .BeEmpty();
        }

        // Pass 2: clear failure -> runA's blob deletes, MarkBlobDeleted preserves terminal UpdatedAt, child + parent delete cleanly.
        tenantBlobStorage.FailTenantId = null;
        var pass2 = await retention.PurgeAsync(AbortToken);
        pass2.DeletedRuns.Should().Be(1);
        pass2.DeletedRowResults.Should().Be(1);
        pass2.DeletedBlobs.Should().Be(1);
        pass2.FailedBlobDeletes.Should().Be(0);

        using (currentTenant.Change(tenantA))
        {
            (await inspector.GetAsync(runA.ImportId, AbortToken)).Should().BeNull();
            (await inspector.ListRowResultsAsync(runA.ImportId, cancellationToken: AbortToken))
                .Items.Should()
                .BeEmpty();
        }
    }

    private async Task<TabularImportRun> _CompleteRunAsync(ITabularImportPipeline pipeline, string csv, string fileName)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Csv,
                FileName = fileName,
                Content = stream,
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

        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        return confirmed.Run;
    }

    private sealed class TenantCheckingBlobStorage : IBlobStorage
    {
        private readonly InMemoryTestBlobStorage _inner = new();
        private ICurrentTenant? _currentTenant;

        public string? FailTenantId { get; set; }

        public List<string?> ObservedDeleteTenants { get; } = [];

        public void Bind(ICurrentTenant currentTenant) => _currentTenant = currentTenant;

        public bool RequiresContainerProvisioning => false;

        public ValueTask UploadAsync(
            BlobLocation location,
            Stream content,
            string? contentType = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default
        ) => _inner.UploadAsync(location, content, contentType, metadata, cancellationToken);

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
            string container,
            IReadOnlyCollection<BlobUploadRequest> blobs,
            CancellationToken cancellationToken = default
        ) => _inner.BulkUploadAsync(container, blobs, cancellationToken);

        public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
        {
            var tenantId = _currentTenant?.Id;
            ObservedDeleteTenants.Add(tenantId);
            if (FailTenantId is not null && string.Equals(tenantId, FailTenantId, StringComparison.Ordinal))
            {
                throw new IOException($"Simulated failure for secret path {location.Container}/{location.Path}");
            }

            return _inner.DeleteAsync(location, cancellationToken);
        }

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
            string container,
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default
        )
        {
            var tenantId = _currentTenant?.Id;
            ObservedDeleteTenants.Add(tenantId);
            if (FailTenantId is not null && string.Equals(tenantId, FailTenantId, StringComparison.Ordinal))
            {
                IReadOnlyList<BlobBulkResult> failed =
                [
                    .. paths.Select(path =>
                        BlobBulkResult.Failed(
                            new BlobLocation(container, path),
                            new IOException($"Simulated failure for secret path {container}/{path}")
                        )
                    ),
                ];
                return ValueTask.FromResult(failed);
            }

            return _inner.BulkDeleteAsync(container, paths, cancellationToken);
        }

        public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            _inner.DeleteAllAsync(query, cancellationToken);

        public ValueTask<bool> MoveAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => _inner.MoveAsync(source, destination, cancellationToken);

        public ValueTask<bool> CopyAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => _inner.CopyAsync(source, destination, cancellationToken);

        public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
            _inner.ExistsAsync(location, cancellationToken);

        public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => _inner.OpenReadStreamAsync(location, cancellationToken);

        public ValueTask<BlobInfo?> GetBlobInfoAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => _inner.GetBlobInfoAsync(location, cancellationToken);

        public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            _inner.ListAsync(query, cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class CapturedLogProvider : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => new SinkLogger(Warnings);

        public void Dispose() { }

        private sealed class SinkLogger(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (logLevel >= LogLevel.Warning)
                {
                    warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
