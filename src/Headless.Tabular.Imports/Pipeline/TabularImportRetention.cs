// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Pipeline;

#pragma warning disable MA0048 // Retention target adapter lives beside its retention service.

/// <summary>
/// Two-phase bounded retention for terminal tabular import runs: deletes any remaining staged blobs inside each run's
/// tenant scope without advancing terminal <c>UpdatedAt</c>, then deletes child row results and parent run rows
/// transactionally.
/// </summary>
internal sealed class TabularImportRetention(
    ITabularImportStore store,
    IServiceProvider serviceProvider,
    ICurrentTenant currentTenant,
    IOptionsMonitor<TabularImportsOptions> options,
    TimeProvider timeProvider,
    ILogger<TabularImportRetention> logger
) : ITabularImportRetention
{
    private const int _MaxConsecutiveBlobFailureGroups = 5;

    public async ValueTask<TabularImportRetentionResult> PurgeAsync(CancellationToken cancellationToken = default)
    {
        var current = options.CurrentValue;
        if (current.Retention.Window is not { } window)
        {
            return TabularImportRetentionResult.Empty;
        }

        IBlobStorage? blobStorage = null;
        TabularRetentionCursor? cursor = null;
        var startedAt = timeProvider.GetTimestamp();
        var totalDeletedRowResults = 0;
        var totalDeletedBlobs = 0;
        var totalFailedBlobDeletes = 0;
        var consecutiveBlobFailureGroups = 0;
        var blobOutageTripped = false;
        var stoppedByBudget = false;

        var drain = await RetentionDrainRunner
            .RunAsync(
                current.Retention,
                async (batchSize, ct) =>
                {
                    var candidates = await store
                        .FindRetentionCandidatesAsync(window, cursor, batchSize, ct)
                        .ConfigureAwait(false);

                    if (candidates.Count == 0)
                    {
                        return new RetentionBatchStep(DeletedCount: 0, HasMoreCandidates: false);
                    }

                    var readyKeys = new List<TabularImportRunKey>(candidates.Count);
                    var pendingBlobGroups =
                        new Dictionary<(string TenantId, string Container), List<TabularRetentionCandidate>>();
                    var batchFailedBlobDeletes = 0;
                    TabularRetentionCandidate? lastVisited = null;

                    foreach (var candidate in candidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        lastVisited = candidate;

                        if (candidate.BlobDeleted)
                        {
                            readyKeys.Add(candidate.Key);
                            continue;
                        }

                        var groupKey = (candidate.Key.TenantId, candidate.StagedBlob.Container);
                        if (!pendingBlobGroups.TryGetValue(groupKey, out var group))
                        {
                            group = [];
                            pendingBlobGroups[groupKey] = group;
                        }

                        group.Add(candidate);
                    }

                    if (pendingBlobGroups.Count > 0)
                    {
                        blobStorage ??= string.IsNullOrWhiteSpace(current.BlobStoreName)
                            ? serviceProvider.GetRequiredService<IBlobStorage>()
                            : serviceProvider.GetRequiredKeyedService<IBlobStorage>(current.BlobStoreName);

                        var newlyDeletedBlobKeys = new List<TabularImportRunKey>();

                        foreach (var ((tenantId, container), group) in pendingBlobGroups)
                        {
                            ct.ThrowIfCancellationRequested();

                            if (
                                blobOutageTripped
                                || timeProvider.GetElapsedTime(startedAt) >= current.Retention.MaxRunDuration
                            )
                            {
                                stoppedByBudget = true;
                                break;
                            }

                            var paths = group
                                .Select(static c => c.StagedBlob.Path)
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            IReadOnlyList<BlobBulkResult>? results = null;
                            var groupThrew = false;

                            try
                            {
                                // Always call Change(...) so host-scoped runs (TenantId == "") explicitly clear any
                                // ambient tenant to null and restore the caller's tenant when disposed.
                                using var tenantScope = currentTenant.Change(
                                    string.IsNullOrEmpty(tenantId) ? null : tenantId
                                );

                                results = await blobStorage.BulkDeleteAsync(container, paths, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
#pragma warning disable CA1031, ERP022 // Transient blob-delete failures are counted without PII; failed rows stay intact for retry.
                            catch (Exception)
                            {
                                groupThrew = true;
                                batchFailedBlobDeletes += group.Count;
                                totalFailedBlobDeletes += group.Count;
                                consecutiveBlobFailureGroups++;
                                if (consecutiveBlobFailureGroups >= _MaxConsecutiveBlobFailureGroups)
                                {
                                    blobOutageTripped = true;
                                    stoppedByBudget = true;
                                    break;
                                }
                            }
#pragma warning restore CA1031, ERP022

                            if (groupThrew || results is null)
                            {
                                continue;
                            }

                            var clearedPaths = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var bulkResult in results)
                            {
                                if (!bulkResult.IsFailed)
                                {
                                    clearedPaths.Add(bulkResult.Path);
                                }
                            }

                            var groupSucceeded = 0;
                            var groupFailed = 0;
                            foreach (var candidate in group)
                            {
                                if (!clearedPaths.Contains(candidate.StagedBlob.Path))
                                {
                                    groupFailed++;
                                    batchFailedBlobDeletes++;
                                    totalFailedBlobDeletes++;
                                }
                                else
                                {
                                    groupSucceeded++;
                                    totalDeletedBlobs++;
                                    newlyDeletedBlobKeys.Add(candidate.Key);
                                    readyKeys.Add(candidate.Key);
                                }
                            }

                            if (groupSucceeded > 0)
                            {
                                consecutiveBlobFailureGroups = 0;
                            }
                            else if (groupFailed > 0)
                            {
                                consecutiveBlobFailureGroups++;
                                if (consecutiveBlobFailureGroups >= _MaxConsecutiveBlobFailureGroups)
                                {
                                    blobOutageTripped = true;
                                    stoppedByBudget = true;
                                    break;
                                }
                            }
                        }

                        // Persist BlobDeleted outside the blob catch so relational store failures propagate immediately.
                        if (newlyDeletedBlobKeys.Count > 0)
                        {
                            await store.MarkBlobsDeletedAsync(newlyDeletedBlobKeys, ct).ConfigureAwait(false);
                        }
                    }

                    if (lastVisited is not null)
                    {
                        cursor = new TabularRetentionCursor(
                            lastVisited.UpdatedAt,
                            lastVisited.Key.TenantId,
                            lastVisited.Key.ImportId
                        );
                    }

                    var batchDeletedRuns = 0;
                    if (readyKeys.Count > 0)
                    {
                        var deleted = await store.DeletePurgeableRunsAsync(readyKeys, window, ct).ConfigureAwait(false);
                        batchDeletedRuns = deleted.DeletedRuns;
                        totalDeletedRowResults += deleted.DeletedRowResults;
                    }

                    if (blobOutageTripped || stoppedByBudget)
                    {
                        return new RetentionBatchStep(
                            DeletedCount: batchDeletedRuns,
                            HasMoreCandidates: false,
                            FailedSideEffects: batchFailedBlobDeletes
                        );
                    }

                    return new RetentionBatchStep(
                        DeletedCount: batchDeletedRuns,
                        HasMoreCandidates: candidates.Count == batchSize,
                        FailedSideEffects: batchFailedBlobDeletes
                    );
                },
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (totalFailedBlobDeletes > 0)
        {
            TabularLog.RetentionBlobDeletesFailed(logger, totalFailedBlobDeletes);
        }

        return new TabularImportRetentionResult
        {
            DeletedRuns = drain.DeletedCount,
            DeletedRowResults = totalDeletedRowResults,
            DeletedBlobs = totalDeletedBlobs,
            FailedBlobDeletes = totalFailedBlobDeletes,
            BatchesExecuted = drain.BatchesExecuted,
            HasMore = drain.HasMore || blobOutageTripped || stoppedByBudget,
        };
    }
}

/// <summary>Registers <see cref="ITabularImportRetention"/> with <see cref="IRetentionRunner"/>.</summary>
internal sealed class TabularImportRetentionTarget(
    ITabularImportRetention retention,
    IOptionsMonitor<TabularImportsOptions> options
) : IRetentionTarget
{
    public const string TargetName = "tabular.imports";

    public string Name => TargetName;

    public bool IsEnabled => options.CurrentValue.Retention.Window is not null;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var result = await retention.PurgeAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionTargetResult
        {
            DeletedCount = result.DeletedRuns,
            BatchesExecuted = result.BatchesExecuted,
            HasMore = result.HasMore,
            FailedSideEffects = result.FailedBlobDeletes,
        };
    }
}
