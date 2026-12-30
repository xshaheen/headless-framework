// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Blobs;
using Headless.UnitOfWork;

namespace Headless.Tabular.Storage;

/// <summary>Provider storage contract implemented by InMemory and the shared relational store (PostgreSQL, SQL Server).</summary>
internal interface ITabularImportStore
{
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    ValueTask<TabularImportRun> InsertStagedAsync(
        TabularImportStageInsert insert,
        CancellationToken cancellationToken = default
    );

    ValueTask<bool> DeleteStagedRunAsync(
        TabularImportRunKey key,
        BlobLocation expectedBlob,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportStoredRun?> GetWithOptionsAsync(
        TabularImportRunKey key,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportRun?> GetAsync(TabularImportRunKey key, CancellationToken cancellationToken = default);

    ValueTask<TabularImportPage> ListAsync(
        string tenantId,
        TabularImportQuery query,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        TabularImportRunKey key,
        TabularImportRowResultQuery query,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string tenantId,
        string? importType,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportRun> RecordPreviewAsync(
        TabularImportRunKey key,
        TabularImportPreviewUpdate update,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularConfirmTransitionResult> TryBeginConfirmAsync(
        IUnitOfWork? unitOfWork,
        TabularImportRunKey key,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        string? confirmedBy = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularConfirmLeaseAcquisition> AcquireConfirmLeaseAsync(
        TabularImportRunKey key,
        string holder,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    );

    ValueTask ReleaseConfirmLeaseAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken = default
    );

    ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork? unitOfWork,
        TabularImportCheckpoint checkpoint,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportRun> CompleteConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        Func<IUnitOfWork, TabularImportRun, CancellationToken, ValueTask>? onCompleting = null,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularImportRun> FailConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        string failureCode,
        string failureMessage,
        CancellationToken cancellationToken = default
    );

    ValueTask<bool> CancelAsync(TabularImportRunKey key, CancellationToken cancellationToken = default);

    ValueTask<TabularSweepClaimResult> ClaimExpiredForSweepAsync(
        int batchSize,
        bool includeCompleted,
        TimeSpan? stalledConfirmTimeout = null,
        CancellationToken cancellationToken = default
    );

    ValueTask MarkBlobDeletedAsync(TabularImportRunKey key, CancellationToken cancellationToken = default);

    ValueTask MarkBlobsDeletedAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    );

    ValueTask RecordBlobDeleteFailuresAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    );

    ValueTask<IReadOnlyList<TabularRetentionCandidate>> FindRetentionCandidatesAsync(
        TimeSpan retentionWindow,
        TabularRetentionCursor? afterCursor,
        int batchSize,
        CancellationToken cancellationToken = default
    );

    ValueTask<TabularRetentionDeleteResult> DeletePurgeableRunsAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        TimeSpan retentionWindow,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Composite primary key of a persisted tabular import run.</summary>
internal readonly record struct TabularImportRunKey(string TenantId, string ImportId) : IComparable<TabularImportRunKey>
{
    public int CompareTo(TabularImportRunKey other)
    {
        var tenantCompare = string.CompareOrdinal(TenantId, other.TenantId);
        return tenantCompare != 0 ? tenantCompare : string.CompareOrdinal(ImportId, other.ImportId);
    }
}

/// <summary>Serialized per-run read options persisted at stage time so preview and confirm parse identically.</summary>
internal sealed record TabularImportStoredOptions
{
    public int? CodePage { get; init; }

    public string? Delimiter { get; init; }

    public TabularQuoteMode QuoteMode { get; init; } = TabularQuoteMode.Strict;

    public string? SheetName { get; init; }

    public int SheetIndex { get; init; }

    public bool HasHeaderRow { get; init; } = true;

    public bool TrimWhitespace { get; init; }
}

/// <summary>Persisted run paired with its stored read options and optional store-clock timestamp.</summary>
internal sealed record TabularImportStoredRun(
    TabularImportRun Run,
    TabularImportStoredOptions ReadOptions,
    DateTimeOffset? StoreNow = null
);

/// <summary>Payload written when staging a new import run.</summary>
internal sealed record TabularImportStageInsert
{
    public required TabularImportRunKey Key { get; init; }

    public required string ImportType { get; init; }

    public required TabularFormat Format { get; init; }

    public required BlobLocation StagedBlob { get; init; }

    public required string FileName { get; init; }

    public required string ContentSha256 { get; init; }

    public required long ByteLength { get; init; }

    public string? OwnerId { get; init; }

    public required string CultureName { get; init; }

    public required TabularImportStoredOptions ReadOptions { get; init; }

    public required TimeSpan PreviewTtl { get; init; }
}

/// <summary>Counts and non-written row results computed during a validate-only preview pass.</summary>
internal sealed record TabularImportPreviewUpdate
{
    public required int TotalRows { get; init; }

    public required int PreviewNewCount { get; init; }

    public required int PreviewUpdateCount { get; init; }

    public required int PreviewSkipCount { get; init; }

    public required int PreviewInvalidCount { get; init; }

    public required int PreviewErrorCount { get; init; }

    public IReadOnlyList<TabularImportRowResult> RowResults { get; init; } = [];
}

/// <summary>Result of attempting a compare-and-set transition from <c>Previewed</c> to <c>Confirming</c>.</summary>
internal sealed record TabularConfirmTransitionResult(TabularImportRun Run, bool NewlyConfirmed);

internal enum TabularConfirmLeaseStatus : byte
{
    Acquired = 1,
    AlreadyTerminal = 2,
    Held = 3,
}

/// <summary>Result of trying to acquire the fenced worker lease for executing a confirmed run.</summary>
internal sealed record TabularConfirmLeaseAcquisition(
    TabularConfirmLeaseStatus Status,
    TabularImportStoredRun? StoredRun,
    long? LeaseGeneration,
    DateTimeOffset? LeaseExpiresAt
);

/// <summary>An expired, cancelled, failed, or completed run whose staged blob still needs deletion.</summary>
internal sealed record TabularExpiredRunCandidate(TabularImportRunKey Key, BlobLocation StagedBlob, bool NewlyExpired);

/// <summary>Result of claiming expired runs and pending blob deletions for a sweep pass.</summary>
internal sealed record TabularSweepClaimResult(int ExpiredRuns, IReadOnlyList<TabularExpiredRunCandidate> Candidates);

/// <summary>Keyset cursor advancing retention candidate scans past runs whose blob deletion failed transiently.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TabularRetentionCursor(DateTimeOffset UpdatedAt, string TenantId, string ImportId);

/// <summary>A terminal, unleased run past the retention window selected for blob cleanup and row deletion.</summary>
internal sealed record TabularRetentionCandidate(
    TabularImportRunKey Key,
    BlobLocation StagedBlob,
    bool BlobDeleted,
    DateTimeOffset UpdatedAt
);

/// <summary>Parent and child counts removed by a single transactional retention delete batch.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TabularRetentionDeleteResult(int DeletedRuns, int DeletedRowResults);
