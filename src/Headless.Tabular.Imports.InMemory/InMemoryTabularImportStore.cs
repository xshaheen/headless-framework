// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;

namespace Headless.Tabular.Imports.InMemory;

/// <summary>
/// In-process import-run ledger store backed by a dictionary under a lock and <see cref="RowLeaseRules" />, matching
/// the exact fencing, expiry, and state-transition semantics of the relational store.
/// </summary>
internal sealed class InMemoryTabularImportStore(TimeProvider timeProvider) : ITabularImportStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TabularImportRunKey, StoredEntry> _entries = [];
    private long _nextGeneration;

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

    public ValueTask<TabularImportRun> InsertStagedAsync(
        TabularImportStageInsert insert,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.ContainsKey(insert.Key))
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

            _entries[insert.Key] = new StoredEntry(
                run,
                insert.ReadOptions,
                new RowLeaseSnapshot(0, RowLeaseState.Idle, ExpiresAt: null, Holder: null, TakeoverCount: 0)
            );
            return ValueTask.FromResult(run);
        }
    }

    public ValueTask<TabularImportStoredRun?> GetWithOptionsAsync(
        TabularImportRunKey key,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(
                _entries.TryGetValue(key, out var entry)
                    ? new TabularImportStoredRun(entry.Run, entry.ReadOptions)
                    : null
            );
        }
    }

    public ValueTask<TabularImportRun?> GetAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_entries.TryGetValue(key, out var entry) ? entry.Run : null);
        }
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

        lock (_gate)
        {
            var matched = _entries
                .Values.Select(static e => e.Run)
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
    }

    public ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        TabularImportRunKey key,
        TabularImportRowResultQuery query,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pageSize = Math.Clamp(query.PageSize, 1, 1_000);

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return ValueTask.FromResult(new TabularImportRowResultPage { Items = [], HasMore = false });
            }

            var matched = entry
                .RowResults.Where(r =>
                    r.RowNumber > query.AfterRowNumber && (query.Outcome is null || r.Outcome == query.Outcome.Value)
                )
                .OrderBy(static r => r.RowNumber)
                .Take(pageSize + 1)
                .ToList();

            var hasMore = matched.Count > pageSize;
            if (hasMore)
            {
                matched.RemoveAt(matched.Count - 1);
            }

            return ValueTask.FromResult(new TabularImportRowResultPage { Items = matched, HasMore = hasMore });
        }
    }

    public ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string tenantId,
        string? importType,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            int staged = 0,
                previewed = 0,
                confirming = 0,
                completed = 0,
                failed = 0,
                expired = 0,
                cancelled = 0;

            foreach (var entry in _entries.Values)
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
    }

    public ValueTask<TabularImportRun> RecordPreviewAsync(
        TabularImportRunKey key,
        TabularImportPreviewUpdate update,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                throw new TabularException(TabularImportsErrors.TabularImportNotFound(key.ImportId));
            }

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

            entry.Run = updated;
            return ValueTask.FromResult(updated);
        }
    }

    public ValueTask<TabularConfirmTransitionResult> TryBeginConfirmAsync(
        IUnitOfWork? unitOfWork,
        TabularImportRunKey key,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
        }

        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                throw new TabularException(TabularImportsErrors.TabularImportNotFound(key.ImportId));
            }

            var run = entry.Run;
            if (!string.Equals(run.ContentSha256, expectedContentSha256, StringComparison.Ordinal))
            {
                throw new TabularException(TabularImportsErrors.TabularImportHashMismatch());
            }

            if (run.Status is TabularImportStatus.Confirming or TabularImportStatus.Completed)
            {
                return ValueTask.FromResult(new TabularConfirmTransitionResult(run, NewlyConfirmed: false));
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
                ConfirmedAt = now,
                UpdatedAt = now,
            };

            if (unitOfWork is null)
            {
                entry.Run = nextRun;
            }
            else
            {
                unitOfWork.OnCompleted(() =>
                {
                    lock (_gate)
                    {
                        if (_entries.TryGetValue(key, out var live) && live.Run.Status == TabularImportStatus.Previewed)
                        {
                            live.Run = nextRun;
                        }
                    }

                    return ValueTask.CompletedTask;
                });
            }

            return ValueTask.FromResult(new TabularConfirmTransitionResult(nextRun, NewlyConfirmed: true));
        }
    }

    public ValueTask<TabularConfirmLeaseAcquisition> AcquireConfirmLeaseAsync(
        TabularImportRunKey key,
        string holder,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                throw new TabularException(TabularImportsErrors.TabularImportNotFound(key.ImportId));
            }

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
                return ValueTask.FromResult(
                    new TabularConfirmLeaseAcquisition(
                        TabularConfirmLeaseStatus.AlreadyTerminal,
                        stored,
                        LeaseGeneration: null,
                        LeaseExpiresAt: null
                    )
                );
            }

            if (run.Status != TabularImportStatus.Confirming)
            {
                throw new TabularException(
                    TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
                );
            }

            var candidateGen = Math.Max(_nextGeneration + 1, entry.Lease.Generation + 1);
            var transition = RowLeaseRules.Grant(
                entry.Lease,
                now,
                leaseDuration,
                new LeaseGrantOptions { Holder = holder, Takeover = LeaseTakeover.Allowed },
                candidateGen
            );

            if (transition.Wrote)
            {
                _nextGeneration = transition.Next.Generation;
                entry.Lease = transition.Next;
            }

            if (transition.Status is LeaseGrantStatus.Granted or LeaseGrantStatus.Takeover)
            {
                return ValueTask.FromResult(
                    new TabularConfirmLeaseAcquisition(
                        TabularConfirmLeaseStatus.Acquired,
                        stored,
                        transition.Next.Generation,
                        transition.Next.ExpiresAt
                    )
                );
            }

            return ValueTask.FromResult(
                new TabularConfirmLeaseAcquisition(
                    TabularConfirmLeaseStatus.Held,
                    stored,
                    LeaseGeneration: null,
                    LeaseExpiresAt: transition.Next.ExpiresAt
                )
            );
        }
    }

    public ValueTask ReleaseConfirmLeaseAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return ValueTask.CompletedTask;
            }

            var released = RowLeaseRules.Release(entry.Lease, leaseGeneration, now);
            if (released.Wrote)
            {
                entry.Lease = released.Next;
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork? unitOfWork,
        TabularImportCheckpoint checkpoint,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
        }

        var key = new TabularImportRunKey(checkpoint.TenantId, checkpoint.ImportId);

        if (unitOfWork is null)
        {
            _ApplyCheckpoint(key, checkpoint, leaseDuration);
            return ValueTask.CompletedTask;
        }

        // Validate lease immediately, then apply on commit so rollback leaves LastCommittedRow untouched.
        lock (_gate)
        {
            _ValidateCheckpointPrecondition(key, checkpoint, timeProvider.GetUtcNow());
        }

        unitOfWork.OnCompleted(() =>
        {
            _ApplyCheckpoint(key, checkpoint, leaseDuration);
            return ValueTask.CompletedTask;
        });

        return ValueTask.CompletedTask;
    }

    private void _ApplyCheckpoint(TabularImportRunKey key, TabularImportCheckpoint checkpoint, TimeSpan leaseDuration)
    {
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            var entry = _ValidateCheckpointPrecondition(key, checkpoint, now);
            var renew = RowLeaseRules.Renew(entry.Lease, checkpoint.LeaseGeneration, now, leaseDuration);
            if (renew.Status != LeaseRenewalStatus.Renewed)
            {
                throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
            }

            entry.Lease = renew.Next;
            entry.RowResults.AddRange(checkpoint.RowResults);
            entry.Run = entry.Run with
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
        }
    }

    private StoredEntry _ValidateCheckpointPrecondition(
        TabularImportRunKey key,
        TabularImportCheckpoint checkpoint,
        DateTimeOffset now
    )
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
        }

        if (
            RowLeaseRules.Judge(entry.Lease, checkpoint.LeaseGeneration, now) != LeaseFenceStatus.Current
            || entry.Run.Status != TabularImportStatus.Confirming
            || entry.Run.Progress.LastCommittedRow >= checkpoint.LastCommittedRow
        )
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
        }

        return entry;
    }

    public ValueTask<TabularImportRun> CompleteConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                throw new TabularException(TabularImportsErrors.TabularImportNotFound(key.ImportId));
            }

            var settled = RowLeaseRules.Settle(entry.Lease, leaseGeneration, now);
            if (settled.Status != LeaseSettlementStatus.Settled)
            {
                throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
            }

            if (settled.Wrote)
            {
                entry.Lease = settled.Next;
                entry.Run = entry.Run with
                {
                    Status = TabularImportStatus.Completed,
                    CompletedAt = now,
                    UpdatedAt = now,
                };
            }

            return ValueTask.FromResult(entry.Run);
        }
    }

    public ValueTask<TabularImportRun> FailConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        string failureCode,
        string failureMessage,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                throw new TabularException(TabularImportsErrors.TabularImportNotFound(key.ImportId));
            }

            var settled = RowLeaseRules.Settle(entry.Lease, leaseGeneration, now);
            if (settled.Status != LeaseSettlementStatus.Settled)
            {
                throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
            }

            if (settled.Wrote)
            {
                entry.Lease = settled.Next;
                entry.Run = entry.Run with
                {
                    Status = TabularImportStatus.Failed,
                    FailureCode = failureCode,
                    FailureMessage = failureMessage,
                    UpdatedAt = now,
                };
            }

            return ValueTask.FromResult(entry.Run);
        }
    }

    public ValueTask<bool> CancelAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (
                !_entries.TryGetValue(key, out var entry)
                || entry.Run.Status is not (TabularImportStatus.Staged or TabularImportStatus.Previewed)
            )
            {
                return ValueTask.FromResult(false);
            }

            entry.Run = entry.Run with { Status = TabularImportStatus.Cancelled, UpdatedAt = now };
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<IReadOnlyList<TabularExpiredRunCandidate>> ClaimExpiredForSweepAsync(
        int batchSize,
        bool includeCompleted,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            var matched = _entries
                .Where(kv =>
                    (
                        kv.Value.Run.Status is TabularImportStatus.Staged or TabularImportStatus.Previewed
                        && kv.Value.Run.ExpiresAt <= now
                    )
                    || (
                        !kv.Value.Run.BlobDeleted
                        && (
                            kv.Value.Run.Status is TabularImportStatus.Expired or TabularImportStatus.Cancelled
                            || (includeCompleted && kv.Value.Run.Status == TabularImportStatus.Completed)
                        )
                    )
                )
                .OrderBy(static kv => kv.Value.Run.ExpiresAt)
                .ThenBy(static kv => kv.Key)
                .Take(batchSize)
                .ToList();

            var results = new List<TabularExpiredRunCandidate>(matched.Count);
            foreach (var (key, entry) in matched)
            {
                var newlyExpired = entry.Run.Status is TabularImportStatus.Staged or TabularImportStatus.Previewed;
                if (newlyExpired)
                {
                    entry.Run = entry.Run with { Status = TabularImportStatus.Expired, UpdatedAt = now };
                }

                results.Add(new TabularExpiredRunCandidate(key, entry.Run.StagedBlob, newlyExpired));
            }

            return ValueTask.FromResult<IReadOnlyList<TabularExpiredRunCandidate>>(results);
        }
    }

    public ValueTask MarkBlobDeletedAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        return MarkBlobsDeletedAsync([key], cancellationToken);
    }

    public ValueTask MarkBlobsDeletedAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (_entries.TryGetValue(key, out var entry))
                {
                    var updatedAt = _IsTerminal(entry.Run.Status) ? entry.Run.UpdatedAt : now;
                    entry.Run = entry.Run with { BlobDeleted = true, UpdatedAt = updatedAt };
                }
            }
        }

        return ValueTask.CompletedTask;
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

        lock (_gate)
        {
            var matched = _entries
                .Values.Where(e =>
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
    }

    public ValueTask<TabularRetentionDeleteResult> DeletePurgeableRunsAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        TimeSpan retentionWindow,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0)
        {
            return ValueTask.FromResult(new TabularRetentionDeleteResult(0, 0));
        }

        var cutoff = timeProvider.GetUtcNow() - retentionWindow;

        lock (_gate)
        {
            var deletedRuns = 0;
            var deletedRowResults = 0;

            foreach (var key in keys)
            {
                if (
                    _entries.TryGetValue(key, out var entry)
                    && _IsTerminal(entry.Run.Status)
                    && entry.Lease.State != RowLeaseState.Active
                    && entry.Run.BlobDeleted
                    && entry.Run.UpdatedAt <= cutoff
                )
                {
                    deletedRowResults += entry.RowResults.Count;
                    _entries.Remove(key);
                    deletedRuns++;
                }
            }

            return ValueTask.FromResult(new TabularRetentionDeleteResult(deletedRuns, deletedRowResults));
        }
    }

    private static bool _IsTerminal(TabularImportStatus status) =>
        status
            is TabularImportStatus.Completed
                or TabularImportStatus.Failed
                or TabularImportStatus.Expired
                or TabularImportStatus.Cancelled;

    private sealed class StoredEntry(
        TabularImportRun run,
        TabularImportStoredOptions readOptions,
        RowLeaseSnapshot lease
    )
    {
        public TabularImportRun Run { get; set; } = run;

        public TabularImportStoredOptions ReadOptions { get; } = readOptions;

        public RowLeaseSnapshot Lease { get; set; } = lease;

        public List<TabularImportRowResult> RowResults { get; } = [];
    }
}
