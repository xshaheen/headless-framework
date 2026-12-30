// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Blobs;
using Headless.Checks;
using Headless.Fencing;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Tabular.Imports.InMemory;

/// <summary>
/// In-process import-run ledger store backed by <see cref="InMemoryRowTable{TKey, TRow}" /> and
/// <see cref="RowLeaseRules" />, matching the exact row-locking, fencing, expiry, and state-transition semantics of
/// the relational store.
/// </summary>
internal sealed class InMemoryTabularImportStore(TimeProvider timeProvider, IUnitOfWorkFactory unitOfWorkFactory)
    : ITabularImportStore,
        IDisposable
{
    private readonly InMemoryRowTable<TabularImportRunKey, StoredEntry> _table = new(static key =>
        $"{key.TenantId}\0{key.ImportId}"
    );
    private long _nextGeneration;

    public void Dispose()
    {
        _table.Dispose();
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; tabular import checkpointing requires an active unit."
            );
        }

        if (unitOfWork.Resource is IRelationalUnitOfWorkResource)
        {
            throw new InvalidOperationException(
                "Headless.Tabular.Imports.InMemory cannot enlist in a relational unit of work because its ledger is in memory and would not roll back with the database transaction. Use UsePostgreSql or UseSqlServer, or begin a resource-less unit of work."
            );
        }
    }

    public async ValueTask<TabularImportRun> InsertStagedAsync(
        TabularImportStageInsert insert,
        CancellationToken cancellationToken = default
    )
    {
        using var _ = await _table.LockAsync(insert.Key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        if (_table.Read(insert.Key) is not null)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportInvalidState(insert.Key.ImportId, "Duplicate")
            );
        }

        var run = new TabularImportRun
        {
            ImportId = insert.Key.ImportId,
            TenantId = insert.Key.TenantId,
            ImportType = insert.ImportType,
            Format = insert.Format,
            StagedBlob = insert.StagedBlob,
            FileName = insert.FileName,
            ContentSha256 = insert.ContentSha256,
            ByteLength = insert.ByteLength,
            OwnerId = insert.OwnerId,
            CultureName = insert.CultureName,
            Status = TabularImportStatus.Staged,
            ConfirmMode = null,
            Progress = new TabularImportProgress(),
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + insert.PreviewTtl,
            BlobDeleted = false,
        };

        _table.Write(
            insert.Key,
            new StoredEntry(
                run,
                insert.ReadOptions,
                new RowLeaseSnapshot(0, RowLeaseState.Idle, ExpiresAt: null, Holder: null, TakeoverCount: 0),
                []
            )
        );

        return run;
    }

    public async ValueTask<bool> DeleteStagedRunAsync(
        TabularImportRunKey key,
        BlobLocation expectedBlob,
        CancellationToken cancellationToken = default
    )
    {
        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        if (
            _table.Read(key) is not { } entry
            || !entry.Run.StagedBlob.Equals(expectedBlob)
            || entry.Run.Status
                is not (TabularImportStatus.Staged or TabularImportStatus.Cancelled or TabularImportStatus.Expired)
        )
        {
            return false;
        }

        _table.Write(key, row: null);
        return true;
    }

    public ValueTask<TabularImportStoredRun?> GetWithOptionsAsync(
        TabularImportRunKey key,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        return ValueTask.FromResult(
            _table.Read(key) is { } entry ? new TabularImportStoredRun(entry.Run, entry.ReadOptions, now) : null
        );
    }

    public ValueTask<TabularImportRun?> GetAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(_table.Read(key)?.Run);
    }

    public ValueTask<TabularImportPage> ListAsync(
        string tenantId,
        TabularImportQuery query,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var offset = Math.Max(0, query.Offset);

        var matched = _table
            .Rows.Values.Select(static e => e.Run)
            .Where(r =>
                string.Equals(r.TenantId, tenantId, StringComparison.Ordinal)
                && (
                    string.IsNullOrWhiteSpace(query.ImportType)
                    || string.Equals(r.ImportType, query.ImportType, StringComparison.Ordinal)
                )
                && (query.Status is null || r.Status == query.Status.Value)
                && (
                    string.IsNullOrWhiteSpace(query.OwnerId)
                    || string.Equals(r.OwnerId, query.OwnerId, StringComparison.Ordinal)
                )
                && (
                    string.IsNullOrWhiteSpace(query.ContentSha256)
                    || string.Equals(r.ContentSha256, query.ContentSha256, StringComparison.Ordinal)
                )
            )
            .OrderByDescending(static r => r.CreatedAt)
            .ThenByDescending(static r => r.ImportId, StringComparer.Ordinal)
            .Skip(offset)
            .Take(pageSize + 1)
            .ToList();

        var hasMore = matched.Count > pageSize;
        if (hasMore)
        {
            matched.RemoveAt(matched.Count - 1);
        }

        return ValueTask.FromResult(new TabularImportPage { Items = matched, HasMore = hasMore });
    }

    public ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        TabularImportRunKey key,
        TabularImportRowResultQuery query,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pageSize = Math.Clamp(query.PageSize, 1, 1_000);

        if (_table.Read(key) is not { } entry)
        {
            return ValueTask.FromResult(new TabularImportRowResultPage { Items = [], HasMore = false });
        }

        var matched = entry
            .RowResults.Select(static stored => stored.Result)
            .Where(r =>
                (
                    query.AfterIssueIndex is { } afterIssue
                        ? r.RowNumber > query.AfterRowNumber
                            || (r.RowNumber == query.AfterRowNumber && r.IssueIndex > afterIssue)
                        : r.RowNumber > query.AfterRowNumber
                ) && (query.Outcome is null || r.Outcome == query.Outcome.Value)
            )
            .OrderBy(static r => r.RowNumber)
            .ThenBy(static r => r.IssueIndex)
            .Take(pageSize + 1)
            .ToList();

        var hasMore = matched.Count > pageSize;
        if (hasMore)
        {
            matched.RemoveAt(matched.Count - 1);
        }

        return ValueTask.FromResult(new TabularImportRowResultPage { Items = matched, HasMore = hasMore });
    }

    public ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string tenantId,
        string? importType,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        int staged = 0,
            previewed = 0,
            confirming = 0,
            completed = 0,
            failed = 0,
            expired = 0,
            cancelled = 0;

        foreach (var entry in _table.Rows.Values)
        {
            var r = entry.Run;
            if (!string.Equals(r.TenantId, tenantId, StringComparison.Ordinal))
            {
                continue;
            }

            if (
                !string.IsNullOrWhiteSpace(importType)
                && !string.Equals(r.ImportType, importType, StringComparison.Ordinal)
            )
            {
                continue;
            }

            switch (r.Status)
            {
                case TabularImportStatus.Staged:
                    staged++;
                    break;
                case TabularImportStatus.Previewed:
                    previewed++;
                    break;
                case TabularImportStatus.Confirming:
                    confirming++;
                    break;
                case TabularImportStatus.Completed:
                    completed++;
                    break;
                case TabularImportStatus.Failed:
                    failed++;
                    break;
                case TabularImportStatus.Expired:
                    expired++;
                    break;
                case TabularImportStatus.Cancelled:
                    cancelled++;
                    break;
            }
        }

        return ValueTask.FromResult(
            new TabularImportStatusCounts
            {
                Staged = staged,
                Previewed = previewed,
                Confirming = confirming,
                Completed = completed,
                Failed = failed,
                Expired = expired,
                Cancelled = cancelled,
            }
        );
    }

    public async ValueTask<TabularImportRun> RecordPreviewAsync(
        TabularImportRunKey key,
        TabularImportPreviewUpdate update,
        CancellationToken cancellationToken = default
    )
    {
        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        var entry = _table.Read(key) ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

        if (entry.Run.Status == TabularImportStatus.Expired || entry.Run.ExpiresAt <= now)
        {
            throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
        }

        if (entry.Run.Status is not (TabularImportStatus.Staged or TabularImportStatus.Previewed))
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportInvalidState(key.ImportId, entry.Run.Status.ToString())
            );
        }

        var updated = entry.Run with
        {
            Status = TabularImportStatus.Previewed,
            PreviewedAt = now,
            UpdatedAt = now,
            Progress = entry.Run.Progress with
            {
                TotalRows = update.TotalRows,
                PreviewNewCount = update.PreviewNewCount,
                PreviewUpdateCount = update.PreviewUpdateCount,
                PreviewSkipCount = update.PreviewSkipCount,
                PreviewInvalidCount = update.PreviewInvalidCount,
                PreviewErrorCount = update.PreviewErrorCount,
            },
        };

        var previewRows =
            update.RowResults.Count == 0
                ? ImmutableList<StoredRowResult>.Empty
                : [.. update.RowResults.Select(static r => new StoredRowResult(r, IsPreview: true))];

        _table.Write(key, entry with { Run = updated, RowResults = previewRows });
        return updated;
    }

    public async ValueTask<TabularConfirmTransitionResult> TryBeginConfirmAsync(
        IUnitOfWork? unitOfWork,
        TabularImportRunKey key,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        string? confirmedBy = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
            var transaction = _table.Join(unitOfWork);
            await transaction.LockAsync(key, cancellationToken).ConfigureAwait(false);
            var now = transaction.Now(timeProvider);
            var entry = transaction.Read(key);

            var (result, nextEntry) = _EvaluateBeginConfirm(
                key,
                entry,
                expectedContentSha256,
                mode,
                allowInvalidRows,
                confirmedBy,
                metadata,
                now
            );

            if (nextEntry is not null)
            {
                transaction.Stage(key, nextEntry);
            }

            return result;
        }

        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var currentNow = timeProvider.GetUtcNow();
        var committed = _table.Read(key);

        var (autonomousResult, autonomousNext) = _EvaluateBeginConfirm(
            key,
            committed,
            expectedContentSha256,
            mode,
            allowInvalidRows,
            confirmedBy,
            metadata,
            currentNow
        );

        if (autonomousNext is not null)
        {
            _table.Write(key, autonomousNext);
        }

        return autonomousResult;
    }

    private static (TabularConfirmTransitionResult Result, StoredEntry? NextEntry) _EvaluateBeginConfirm(
        TabularImportRunKey key,
        StoredEntry? entry,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        string? confirmedBy,
        IReadOnlyDictionary<string, string>? metadata,
        DateTimeOffset now
    )
    {
        if (entry is null)
        {
            throw new TabularException(TabularImportsErrors.TabularImportNotFound());
        }

        var run = entry.Run;
        if (!string.Equals(run.ContentSha256, expectedContentSha256, StringComparison.Ordinal))
        {
            throw new TabularException(TabularImportsErrors.TabularImportHashMismatch());
        }

        if (run.Status is TabularImportStatus.Confirming or TabularImportStatus.Completed)
        {
            return (new TabularConfirmTransitionResult(run, NewlyConfirmed: false), null);
        }

        if (
            run.Status == TabularImportStatus.Expired
            || (run.Status == TabularImportStatus.Previewed && run.ExpiresAt <= now)
        )
        {
            throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
        }

        if (run.Status != TabularImportStatus.Previewed)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
            );
        }

        if (!allowInvalidRows && run.Progress.PreviewInvalidCount > 0)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportHasInvalidRows(run.Progress.PreviewInvalidCount)
            );
        }

        var nextRun = run with
        {
            Status = TabularImportStatus.Confirming,
            ConfirmMode = mode,
            ConfirmedBy = confirmedBy,
            Metadata = metadata,
            ConfirmedAt = now,
            UpdatedAt = now,
        };

        return (new TabularConfirmTransitionResult(nextRun, NewlyConfirmed: true), entry with { Run = nextRun });
    }

    public async ValueTask<TabularConfirmLeaseAcquisition> AcquireConfirmLeaseAsync(
        TabularImportRunKey key,
        string holder,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        var entry = _table.Read(key) ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

        var run = entry.Run;
        var stored = new TabularImportStoredRun(run, entry.ReadOptions);

        if (
            run.Status
            is TabularImportStatus.Completed
                or TabularImportStatus.Failed
                or TabularImportStatus.Cancelled
                or TabularImportStatus.Expired
        )
        {
            return new TabularConfirmLeaseAcquisition(
                TabularConfirmLeaseStatus.AlreadyTerminal,
                stored,
                LeaseGeneration: null,
                LeaseExpiresAt: null
            );
        }

        if (run.Status != TabularImportStatus.Confirming)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
            );
        }

        var candidateGen = Interlocked.Increment(ref _nextGeneration);
        var transition = RowLeaseRules.Grant(
            entry.Lease,
            now,
            leaseDuration,
            new LeaseGrantOptions { Holder = holder, Takeover = LeaseTakeover.Allowed },
            candidateGen
        );

        if (transition.Wrote)
        {
            _table.Write(key, entry with { Lease = transition.Next });
        }

        if (transition.Status is LeaseGrantStatus.Granted or LeaseGrantStatus.Takeover)
        {
            return new TabularConfirmLeaseAcquisition(
                TabularConfirmLeaseStatus.Acquired,
                stored,
                transition.Next.Generation,
                transition.Next.ExpiresAt
            );
        }

        return new TabularConfirmLeaseAcquisition(
            TabularConfirmLeaseStatus.Held,
            stored,
            LeaseGeneration: null,
            LeaseExpiresAt: transition.Next.ExpiresAt
        );
    }

    public async ValueTask ReleaseConfirmLeaseAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken = default
    )
    {
        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        if (_table.Read(key) is not { } entry)
        {
            return;
        }

        var released = RowLeaseRules.Release(entry.Lease, leaseGeneration, now);
        if (released.Wrote)
        {
            _table.Write(key, entry with { Run = entry.Run with { UpdatedAt = now }, Lease = released.Next });
        }
    }

    public async ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork? unitOfWork,
        TabularImportCheckpoint checkpoint,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        var minRowNumber = TabularRequestResolver.ValidateCheckpointRowResults(checkpoint);
        var key = new TabularImportRunKey(checkpoint.TenantId, checkpoint.ImportId);

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
            var transaction = _table.Join(unitOfWork);
            await transaction.LockAsync(key, cancellationToken).ConfigureAwait(false);
            var now = transaction.Now(timeProvider);
            var nextEntry = _ApplyCheckpoint(transaction.Read(key), checkpoint, minRowNumber, leaseDuration, now);
            transaction.Stage(key, nextEntry);
            return;
        }

        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var currentNow = timeProvider.GetUtcNow();
        var updated = _ApplyCheckpoint(_table.Read(key), checkpoint, minRowNumber, leaseDuration, currentNow);
        _table.Write(key, updated);
    }

    private static StoredEntry _ApplyCheckpoint(
        StoredEntry? entry,
        TabularImportCheckpoint checkpoint,
        int? minRowNumber,
        TimeSpan leaseDuration,
        DateTimeOffset now
    )
    {
        var minRequiredAdvance = minRowNumber ?? checkpoint.LastCommittedRow;

        if (
            entry is null
            || RowLeaseRules.Judge(entry.Lease, checkpoint.LeaseGeneration, now) != LeaseFenceStatus.Current
            || entry.Run.Status != TabularImportStatus.Confirming
            || entry.Run.Progress.LastCommittedRow >= checkpoint.LastCommittedRow
            || entry.Run.Progress.LastCommittedRow >= minRequiredAdvance
        )
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
        }

        var renew = RowLeaseRules.Renew(entry.Lease, checkpoint.LeaseGeneration, now, leaseDuration);
        if (renew.Status != LeaseRenewalStatus.Renewed)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
        }

        var retained = entry.RowResults.RemoveAll(r =>
            r.IsPreview && r.Result.RowNumber <= checkpoint.LastCommittedRow
        );

        if (checkpoint.RowResults.Count > 0 && retained.Count > 0)
        {
            var existingKeys = retained
                .Where(static r => !r.IsPreview)
                .Select(static r => (r.Result.RowNumber, r.Result.IssueIndex))
                .ToHashSet();
            foreach (var result in checkpoint.RowResults)
            {
                if (existingKeys.Contains((result.RowNumber, result.IssueIndex)))
                {
                    throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
                }
            }
        }

        var nextRowResults =
            checkpoint.RowResults.Count == 0
                ? retained
                : retained.AddRange(checkpoint.RowResults.Select(static r => new StoredRowResult(r, IsPreview: false)));

        var nextRun = entry.Run with
        {
            UpdatedAt = now,
            Progress = entry.Run.Progress with
            {
                LastCommittedRow = checkpoint.LastCommittedRow,
                CommittedNewCount = entry.Run.Progress.CommittedNewCount + checkpoint.DeltaNewCount,
                CommittedUpdateCount = entry.Run.Progress.CommittedUpdateCount + checkpoint.DeltaUpdateCount,
                CommittedSkipCount = entry.Run.Progress.CommittedSkipCount + checkpoint.DeltaSkipCount,
                CommittedInvalidCount = entry.Run.Progress.CommittedInvalidCount + checkpoint.DeltaInvalidCount,
            },
        };

        return entry with
        {
            Run = nextRun,
            Lease = renew.Next,
            RowResults = nextRowResults,
        };
    }

    public async ValueTask<TabularImportRun> CompleteConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        Func<IUnitOfWork, TabularImportRun, CancellationToken, ValueTask>? onCompleting = null,
        CancellationToken cancellationToken = default
    )
    {
        if (onCompleting is not null)
        {
            TabularImportRun? completedRun = null;

            await unitOfWorkFactory
                .RunAsync(
                    async (unitOfWork, ct) =>
                    {
                        var transaction = _table.Join(unitOfWork);
                        await transaction.LockAsync(key, ct).ConfigureAwait(false);
                        var now = transaction.Now(timeProvider);

                        var (nextRun, nextEntry) = _EvaluateCompleteConfirm(
                            key,
                            transaction.Read(key),
                            leaseGeneration,
                            now
                        );

                        if (nextEntry is not null)
                        {
                            transaction.Stage(key, nextEntry);
                        }

                        await onCompleting(unitOfWork, nextRun, ct).ConfigureAwait(false);

                        if (unitOfWork.State != UnitOfWorkState.Active)
                        {
                            throw new InvalidOperationException(
                                $"The completion hook ended the unit of work ({unitOfWork.State}); completion did not commit."
                            );
                        }

                        completedRun = nextRun;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            return completedRun!;
        }

        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var currentNow = timeProvider.GetUtcNow();

        var (autonomousRun, autonomousNext) = _EvaluateCompleteConfirm(
            key,
            _table.Read(key),
            leaseGeneration,
            currentNow
        );
        if (autonomousNext is not null)
        {
            _table.Write(key, autonomousNext);
        }

        return autonomousRun;
    }

    private static (TabularImportRun Run, StoredEntry? NextEntry) _EvaluateCompleteConfirm(
        TabularImportRunKey key,
        StoredEntry? entry,
        long leaseGeneration,
        DateTimeOffset now
    )
    {
        if (entry is null)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
        }

        var settled = RowLeaseRules.Settle(entry.Lease, leaseGeneration, now);
        if (settled.Status != LeaseSettlementStatus.Settled)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
        }

        if (!settled.Wrote)
        {
            if (entry.Run.Status != TabularImportStatus.Completed)
            {
                throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
            }

            return (entry.Run, null);
        }

        var nextRun = entry.Run with { Status = TabularImportStatus.Completed, CompletedAt = now, UpdatedAt = now };
        var finalRowResults = entry.RowResults.RemoveAll(static r => r.IsPreview);

        return (nextRun, entry with { Run = nextRun, Lease = settled.Next, RowResults = finalRowResults });
    }

    public async ValueTask<TabularImportRun> FailConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        string failureCode,
        string failureMessage,
        CancellationToken cancellationToken = default
    )
    {
        var truncatedCode = TabularRequestResolver.SanitizeAndTruncateText(
            failureCode,
            TabularImportFieldLimits.FailureCodeMaxLength
        );
        var truncatedMessage = TabularRequestResolver.SanitizeAndTruncateText(
            failureMessage,
            TabularImportFieldLimits.FailureMessageMaxLength
        );

        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        var entry = _table.Read(key)
            ?? throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));

        var settled = RowLeaseRules.Settle(entry.Lease, leaseGeneration, now);
        if (settled.Status != LeaseSettlementStatus.Settled)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
        }

        if (!settled.Wrote)
        {
            if (entry.Run.Status != TabularImportStatus.Failed)
            {
                throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
            }

            return entry.Run;
        }

        var nextRun = entry.Run with
        {
            Status = TabularImportStatus.Failed,
            FailureCode = truncatedCode,
            FailureMessage = truncatedMessage,
            UpdatedAt = now,
        };

        _table.Write(key, entry with { Run = nextRun, Lease = settled.Next });
        return nextRun;
    }

    public async ValueTask<bool> CancelAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        if (
            _table.Read(key) is not { } entry
            || entry.Run.Status is not (TabularImportStatus.Staged or TabularImportStatus.Previewed)
            || entry.Run.ExpiresAt <= now
        )
        {
            return false;
        }

        _table.Write(
            key,
            entry with
            {
                Run = entry.Run with { Status = TabularImportStatus.Cancelled, UpdatedAt = now },
            }
        );
        return true;
    }

    public ValueTask<TabularSweepClaimResult> ClaimExpiredForSweepAsync(
        int batchSize,
        bool includeCompleted,
        TimeSpan? stalledConfirmTimeout = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        var candidates = _table
            .Rows.Where(kv => _IsSweepCandidate(kv.Value, now, includeCompleted, stalledConfirmTimeout))
            .OrderBy(static kv => kv.Value.BlobDeleteAttempts)
            .ThenBy(static kv => kv.Value.Run.ExpiresAt)
            .ThenBy(static kv => kv.Key)
            .Select(static kv => kv.Key)
            .ToList();

        var results = new List<TabularExpiredRunCandidate>(Math.Min(batchSize, candidates.Count));
        var expiredRuns = 0;
        var claimed = 0;

        foreach (var key in candidates)
        {
            if (claimed >= batchSize)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Skip keys locked by an active unit of work (the in-memory counterpart of SKIP LOCKED).
            using var lockReleaser = _table.TryLock(key);
            if (lockReleaser is null)
            {
                continue;
            }

            var currentNow = timeProvider.GetUtcNow();
            if (
                _table.Read(key) is not { } entry
                || !_IsSweepCandidate(entry, currentNow, includeCompleted, stalledConfirmTimeout)
            )
            {
                continue;
            }

            claimed++;
            var newlyExpired =
                entry.Run.Status is TabularImportStatus.Staged or TabularImportStatus.Previewed
                || (
                    stalledConfirmTimeout is { } timeout
                    && entry.Run.Status == TabularImportStatus.Confirming
                    && _IsStalledConfirm(entry, currentNow, timeout)
                );
            if (newlyExpired)
            {
                var nextLease =
                    entry.Run.Status == TabularImportStatus.Confirming && entry.Lease.State == RowLeaseState.Active
                        ? RowLeaseRules.AbandonIfExpired(entry.Lease, currentNow).Next
                        : entry.Lease;

                _table.Write(
                    key,
                    entry with
                    {
                        Run = entry.Run with { Status = TabularImportStatus.Expired, UpdatedAt = currentNow },
                        Lease = nextLease,
                    }
                );
                expiredRuns++;
            }

            if (!entry.Run.BlobDeleted)
            {
                results.Add(new TabularExpiredRunCandidate(key, entry.Run.StagedBlob, newlyExpired));
            }
        }

        return ValueTask.FromResult(new TabularSweepClaimResult(expiredRuns, results));
    }

    public ValueTask MarkBlobDeletedAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        return MarkBlobsDeletedAsync([key], cancellationToken);
    }

    public async ValueTask MarkBlobsDeletedAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0)
        {
            return;
        }

        foreach (var key in keys.Distinct().Order())
        {
            using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();

            if (_table.Read(key) is { } entry)
            {
                var updatedAt = _IsTerminal(entry.Run.Status) ? entry.Run.UpdatedAt : now;
                _table.Write(key, entry with { Run = entry.Run with { BlobDeleted = true, UpdatedAt = updatedAt } });
            }
        }
    }

    public async ValueTask RecordBlobDeleteFailuresAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0)
        {
            return;
        }

        foreach (var key in keys.Distinct().Order())
        {
            using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);

            if (_table.Read(key) is { } entry && !entry.Run.BlobDeleted)
            {
                var nextAttempts =
                    entry.BlobDeleteAttempts < int.MaxValue ? entry.BlobDeleteAttempts + 1 : int.MaxValue;
                _table.Write(key, entry with { BlobDeleteAttempts = nextAttempts });
            }
        }
    }

    public ValueTask<IReadOnlyList<TabularRetentionCandidate>> FindRetentionCandidatesAsync(
        TimeSpan retentionWindow,
        TabularRetentionCursor? afterCursor,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cutoff = timeProvider.GetUtcNow() - retentionWindow;

        var matched = _table
            .Rows.Values.Where(e =>
                _IsTerminal(e.Run.Status)
                && e.Lease.State != RowLeaseState.Active
                && e.Run.UpdatedAt <= cutoff
                && (
                    afterCursor is not { } c
                    || e.Run.UpdatedAt > c.UpdatedAt
                    || (
                        e.Run.UpdatedAt == c.UpdatedAt
                        && (
                            string.CompareOrdinal(e.Run.TenantId, c.TenantId) > 0
                            || (
                                string.Equals(e.Run.TenantId, c.TenantId, StringComparison.Ordinal)
                                && string.CompareOrdinal(e.Run.ImportId, c.ImportId) > 0
                            )
                        )
                    )
                )
            )
            .OrderBy(static e => e.Run.UpdatedAt)
            .ThenBy(static e => e.Run.TenantId, StringComparer.Ordinal)
            .ThenBy(static e => e.Run.ImportId, StringComparer.Ordinal)
            .Take(batchSize)
            .Select(static e => new TabularRetentionCandidate(
                new TabularImportRunKey(e.Run.TenantId, e.Run.ImportId),
                e.Run.StagedBlob,
                e.Run.BlobDeleted,
                e.Run.UpdatedAt
            ))
            .ToList();

        return ValueTask.FromResult<IReadOnlyList<TabularRetentionCandidate>>(matched);
    }

    public async ValueTask<TabularRetentionDeleteResult> DeletePurgeableRunsAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        TimeSpan retentionWindow,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0)
        {
            return new TabularRetentionDeleteResult(0, 0);
        }

        var deletedRuns = 0;
        var deletedRowResults = 0;

        foreach (var key in keys.Distinct().Order())
        {
            using var _ = await _table.LockAsync(key, cancellationToken).ConfigureAwait(false);
            var cutoff = timeProvider.GetUtcNow() - retentionWindow;

            if (
                _table.Read(key) is { } entry
                && _IsTerminal(entry.Run.Status)
                && entry.Lease.State != RowLeaseState.Active
                && entry.Run.BlobDeleted
                && entry.Run.UpdatedAt <= cutoff
            )
            {
                deletedRowResults += entry.RowResults.Count;
                _table.Write(key, row: null);
                deletedRuns++;
            }
        }

        return new TabularRetentionDeleteResult(deletedRuns, deletedRowResults);
    }

    private static bool _IsSweepCandidate(
        StoredEntry entry,
        DateTimeOffset now,
        bool includeCompleted,
        TimeSpan? stalledConfirmTimeout
    )
    {
        var run = entry.Run;
        return (run.Status is TabularImportStatus.Staged or TabularImportStatus.Previewed && run.ExpiresAt <= now)
            || (
                stalledConfirmTimeout is { } timeout
                && run.Status == TabularImportStatus.Confirming
                && _IsStalledConfirm(entry, now, timeout)
            )
            || (
                !run.BlobDeleted
                && (
                    run.Status
                        is TabularImportStatus.Expired
                            or TabularImportStatus.Cancelled
                            or TabularImportStatus.Failed
                    || (includeCompleted && run.Status == TabularImportStatus.Completed)
                )
            );
    }

    private static bool _IsStalledConfirm(StoredEntry entry, DateTimeOffset now, TimeSpan stalledConfirmTimeout)
    {
        var cutoff = now - stalledConfirmTimeout;
        return entry.Lease.State == RowLeaseState.Active
            ? entry.Lease.ExpiresAt <= cutoff
            : entry.Run.UpdatedAt <= cutoff;
    }

    private static bool _IsTerminal(TabularImportStatus status) =>
        status
            is TabularImportStatus.Completed
                or TabularImportStatus.Failed
                or TabularImportStatus.Expired
                or TabularImportStatus.Cancelled;

    private readonly record struct StoredRowResult(TabularImportRowResult Result, bool IsPreview);

    private sealed record StoredEntry(
        TabularImportRun Run,
        TabularImportStoredOptions ReadOptions,
        RowLeaseSnapshot Lease,
        ImmutableList<StoredRowResult> RowResults,
        int BlobDeleteAttempts = 0
    );
}
