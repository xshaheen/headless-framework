// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

// Durable workflow step results and per-job checkpoints stored in JobValues.
internal abstract partial class BasePersistenceProvider<TDbContext, TTimeJob, TCronJob>
{
    private const int _ValueDeleteBatchSize = 1000;
    private const int _MaxValueReadDeadlockAttempts = 5;

    private int _jobValuesMapping = _MappingUnknown;

    public Task<JobStoredStepResult> ReadWorkflowStepResultAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);

        if (!JobValuesMapped())
        {
            return Task.FromResult(JobStoredStepResult.Unauthorized);
        }

        return _ExecuteValueReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var reader = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => x.Id == readerJobId && x.WorkflowId != null && x.WorkflowId == workflowId)
                    .Select(x => new
                    {
                        x.Id,
                        x.ParentId,
                        x.TenantId,
                        x.JoinId,
                        x.ResultName,
                        x.Status,
                        x.CompensationForStepId,
                    })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                if (
                    reader is null
                    || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return JobStoredStepResult.Unauthorized;
                }

                // An undo job's read scope is the step it compensates and that step's ancestor chain (plus its own
                // typed fan-out branch value when compensating a branch).
                var anchorId = reader.Id;
                var anchorParentId = reader.ParentId;
                var anchorJoinId = reader.JoinId;
                var anchorResultName = reader.ResultName;
                var anchorStatus = reader.Status;
                var isUndo = reader.CompensationForStepId is not null;

                if (reader.CompensationForStepId is { } compensatedStepId)
                {
                    var compensatedStep = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x => x.Id == compensatedStepId && x.WorkflowId != null && x.WorkflowId == workflowId)
                        .Select(x => new
                        {
                            x.Id,
                            x.ParentId,
                            x.JoinId,
                            x.ResultName,
                            x.Status,
                        })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (compensatedStep is null)
                    {
                        return JobStoredStepResult.Unauthorized;
                    }

                    anchorId = compensatedStep.Id;
                    anchorParentId = compensatedStep.ParentId;
                    anchorJoinId = compensatedStep.JoinId;
                    anchorResultName = compensatedStep.ResultName;
                    anchorStatus = compensatedStep.Status;
                }

                // A branch of a typed FanOut(key, ...) — or an undo compensating that branch — may read its own row
                // via scalar GetStepResultAsync(key).
                if (anchorJoinId is not null && string.Equals(anchorResultName, resultName, StringComparison.Ordinal))
                {
                    return await _ReadStepValueForProducerAsync(dbContext, anchorId, anchorStatus, resultName, ct)
                        .ConfigureAwait(false);
                }

                // Uses the filtered (WorkflowId, ResultName) index. Take up to 2 so a fan-out group (JoinId != null)
                // is detected and refused for scalar reads without scanning the whole group.
                var producers = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x =>
                        x.WorkflowId != null
                        && x.WorkflowId == workflowId
                        && x.ResultName != null
                        && x.ResultName == resultName
                        && x.Function != JobContract.WorkflowCompletionFunction
                    )
                    .Select(x => new
                    {
                        x.Id,
                        x.JoinId,
                        x.Status,
                    })
                    .Take(2)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                if (producers.Length == 0 || Array.Exists(producers, static p => p.JoinId is not null))
                {
                    return JobStoredStepResult.Unauthorized;
                }

                var producer = producers[0];
                var allowed =
                    (isUndo && producer.Id == anchorId)
                    || (
                        producer.Id != anchorId
                        && await _IsStrictPredecessorAsync(dbContext, workflowId, anchorParentId, producer.Id, ct)
                            .ConfigureAwait(false)
                    );
                if (!allowed)
                {
                    return JobStoredStepResult.Unauthorized;
                }

                return await _ReadStepValueForProducerAsync(dbContext, producer.Id, producer.Status, resultName, ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobStoredJoinBranchResult>> ReadWorkflowJoinBranchResultsAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        int maxTotalPayloadBytes,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);
        Argument.IsPositive(maxTotalPayloadBytes);

        if (!JobValuesMapped())
        {
            return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>([]);
        }

        return _ExecuteValueReadWithDeadlockRetryAsync<IReadOnlyList<JobStoredJoinBranchResult>>(
            async (dbContext, ct) =>
            {
                var reader = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => x.Id == readerJobId && x.WorkflowId != null && x.WorkflowId == workflowId)
                    .Select(x => new
                    {
                        x.Id,
                        x.ParentId,
                        x.TenantId,
                        x.CompensationForStepId,
                    })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                if (
                    reader is null
                    || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return [];
                }

                var anchorId = reader.Id;
                var anchorParentId = reader.ParentId;
                if (reader.CompensationForStepId is { } compensatedStepId)
                {
                    var compensatedStep = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x => x.Id == compensatedStepId && x.WorkflowId != null && x.WorkflowId == workflowId)
                        .Select(x => new { x.Id, x.ParentId })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (compensatedStep is null)
                    {
                        return [];
                    }

                    anchorId = compensatedStep.Id;
                    anchorParentId = compensatedStep.ParentId;
                }

                var targetJoinId = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x =>
                        x.WorkflowId != null
                        && x.WorkflowId == workflowId
                        && x.ResultName != null
                        && x.ResultName == resultName
                        && x.JoinId != null
                        && x.Function != JobContract.WorkflowCompletionFunction
                    )
                    .Select(x => (Guid?)x.JoinId)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                if (targetJoinId is not { } joinId)
                {
                    return [];
                }

                // Authorized for the join itself, any strict descendant of the join, or an undo for either.
                if (
                    anchorId != joinId
                    && !await _IsStrictPredecessorAsync(dbContext, workflowId, anchorParentId, joinId, ct)
                        .ConfigureAwait(false)
                )
                {
                    return [];
                }

                // Filter JobValues before the left join so the join key is plain Guid == Guid with no enum converter.
                var stepValues = dbContext
                    .Set<JobValueEntity>()
                    .AsNoTracking()
                    .Where(v =>
                        v.OwnerKind == JobValueOwnerKind.TimeJob
                        && v.ValueKind == JobValueKind.StepResult
                        && v.Name == resultName
                    );

                var query =
                    from branch in dbContext.Set<TTimeJob>().AsNoTracking()
                    where
                        branch.WorkflowId != null
                        && branch.WorkflowId == workflowId
                        && branch.JoinId != null
                        && branch.JoinId == joinId
                        && branch.ResultName != null
                        && branch.ResultName == resultName
                        && branch.Function != JobContract.WorkflowCompletionFunction
                    join value in stepValues on branch.Id equals value.OwnerId into valueGroup
                    from value in valueGroup.DefaultIfEmpty()
                    orderby branch.Id
                    select new
                    {
                        branch.Id,
                        branch.Function,
                        branch.StepName,
                        branch.Status,
                        Version = value != null ? value.Version : null,
                        Payload = value != null ? value.Payload : null,
                    };

                var results = new List<JobStoredJoinBranchResult>();
                long totalPayloadBytes = 0;

                await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
                {
                    if (row.Payload is not null)
                    {
                        totalPayloadBytes += row.Payload.Length;
                        if (totalPayloadBytes > maxTotalPayloadBytes)
                        {
                            throw new InvalidDataException(
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"Join branch result read for '{resultName}' exceeded the {maxTotalPayloadBytes} byte read cap."
                                )
                            );
                        }
                    }

                    results.Add(
                        new JobStoredJoinBranchResult
                        {
                            Id = row.Id,
                            Function = row.Function,
                            Label = row.StepName,
                            Status = row.Status,
                            Version = row.Version,
                            Payload = row.Payload,
                        }
                    );
                }

                // SQL Server orders uniqueidentifier by its last six bytes rather than .NET Guid order, so sort in
                // memory to keep branch order identical across PostgreSQL, SQL Server, and in-memory stores.
                results.Sort(static (left, right) => left.Id.CompareTo(right.Id));
                return results;
            },
            cancellationToken
        );
    }

    public Task<JobStoredCheckpoint?> GetJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        string name,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);

        if (!JobValuesMapped())
        {
            return Task.FromResult<JobStoredCheckpoint?>(null);
        }

        return _ExecuteValueReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var stored = await dbContext
                    .Set<JobValueEntity>()
                    .AsNoTracking()
                    .Where(x =>
                        x.OwnerKind == ownerKind
                        && x.OwnerId == ownerId
                        && x.ValueKind == JobValueKind.Checkpoint
                        && x.Name == name
                    )
                    .Select(x => new
                    {
                        x.Version,
                        x.Payload,
                        x.SavedAt,
                    })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                return stored is null
                    ? null
                    : new JobStoredCheckpoint
                    {
                        Version = stored.Version,
                        Payload = stored.Payload,
                        SavedAt = stored.SavedAt,
                    };
            },
            cancellationToken
        );
    }

    public async Task<bool> SaveJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        int maxKeysPerRow,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);
        JobContract.ValidateVersion(version);
        Argument.IsNotNull(payload);
        Argument.IsPositive(maxKeysPerRow);

        if (!JobValuesMapped())
        {
            throw new InvalidOperationException(
                "Checkpoints require the JobValues table to be mapped in the EF Core model. Call modelBuilder.FinalizeJobsModel or use JobsModelCustomizer."
            );
        }

        var jobType = ownerKind == JobValueOwnerKind.CronJobOccurrence ? JobType.CronJobOccurrence : JobType.TimeJob;
        var row = new FencedRow<Guid>(JobsLeaseTables.For(jobType), ownerId, claimGeneration);

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, bool>(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    var dbContext = attempt.DbContext;

                    // Lock the owner row and verify its active live lease generation and InProgress status on the
                    // database clock in the same transaction, preventing concurrent settlement/reclaim/delete races.
                    bool ownsRow;
                    if (ownerKind == JobValueOwnerKind.CronJobOccurrence)
                    {
                        var set = JobsRowSet
                            .For<CronJobOccurrenceEntity<TCronJob>>(dbContext)
                            .DatabaseNow(nameof(CronJobOccurrenceEntity<>.UpdatedAt));
                        ownsRow = await JobsClaimedWrite
                            .WriteRunningAsync(
                                JobsLeaseRows.CronOccurrences<TCronJob>(dbContext),
                                dbContext,
                                row,
                                set,
                                ct
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var set = JobsRowSet.For<TTimeJob>(dbContext).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                        ownsRow = await JobsClaimedWrite
                            .WriteRunningAsync(JobsLeaseRows.TimeJobs<TTimeJob>(dbContext), dbContext, row, set, ct)
                            .ConfigureAwait(false);
                    }

                    if (!ownsRow)
                    {
                        return false;
                    }

                    var savedAt = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    var values = dbContext.Set<JobValueEntity>();

                    var updated = await values
                        .Where(x =>
                            x.OwnerKind == ownerKind
                            && x.OwnerId == ownerId
                            && x.ValueKind == JobValueKind.Checkpoint
                            && x.Name == name
                        )
                        .ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetProperty(x => x.Version, version)
                                    .SetProperty(x => x.Payload, payload)
                                    .SetProperty(x => x.SavedAt, savedAt),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (updated == 0)
                    {
                        var existingCount = await values
                            .CountAsync(
                                x =>
                                    x.OwnerKind == ownerKind
                                    && x.OwnerId == ownerId
                                    && x.ValueKind == JobValueKind.Checkpoint,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (existingCount >= maxKeysPerRow)
                        {
                            throw new InvalidOperationException(
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"Cannot save checkpoint '{name}': row {ownerId:D} already stores the maximum of {maxKeysPerRow} checkpoint keys."
                                )
                            );
                        }

                        values.Add(
                            new JobValueEntity
                            {
                                OwnerKind = ownerKind,
                                OwnerId = ownerId,
                                ValueKind = JobValueKind.Checkpoint,
                                Name = name,
                                Version = version,
                                Payload = payload,
                                SavedAt = savedAt,
                            }
                        );
                        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    }

                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    protected bool JobValuesMapped()
    {
        var known = Volatile.Read(ref _jobValuesMapping);
        if (known != _MappingUnknown)
        {
            return known == _Mapped;
        }

        using var dbContext = DbContextFactory.CreateDbContext();
        var mapped = dbContext.Model.FindEntityType(typeof(JobValueEntity)) is not null;
        Volatile.Write(ref _jobValuesMapping, mapped ? _Mapped : _NotMapped);

        return mapped;
    }

    protected async Task<DateTimeOffset> GetStoreUtcNowAsync(DbContext dbContext, CancellationToken cancellationToken)
    {
        var storeUtcNow = await JobsStoreClock
            .TryGetStatementUtcNowAsync(dbContext, cancellationToken)
            .ConfigureAwait(false);

        return storeUtcNow is { } instant ? new DateTimeOffset(instant, TimeSpan.Zero) : TimeProvider.GetUtcNow();
    }

    protected async Task ApplySuccessValuesAsync(
        TDbContext dbContext,
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobPendingStepResult? pendingStepResult,
        CancellationToken cancellationToken
    )
    {
        if (!JobValuesMapped())
        {
            return;
        }

        await dbContext
            .Set<JobValueEntity>()
            .Where(x => x.OwnerKind == ownerKind && x.OwnerId == ownerId && x.ValueKind == JobValueKind.Checkpoint)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pendingStepResult is not null && ownerKind == JobValueOwnerKind.TimeJob)
        {
            var savedAt = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
            dbContext
                .Set<JobValueEntity>()
                .Add(
                    new JobValueEntity
                    {
                        OwnerKind = JobValueOwnerKind.TimeJob,
                        OwnerId = ownerId,
                        ValueKind = JobValueKind.StepResult,
                        Name = pendingStepResult.Name,
                        Version = pendingStepResult.Version,
                        Payload = pendingStepResult.Payload,
                        SavedAt = savedAt,
                    }
                );
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    protected async Task DeleteOwnerValuesAsync(
        TDbContext dbContext,
        JobValueOwnerKind ownerKind,
        IReadOnlyCollection<Guid> ownerIds,
        CancellationToken cancellationToken
    )
    {
        if (ownerIds.Count == 0 || !JobValuesMapped())
        {
            return;
        }

        var distinct = ownerIds as Guid[] ?? [.. ownerIds.Distinct()];
        foreach (var chunk in distinct.Chunk(_ValueDeleteBatchSize))
        {
            await dbContext
                .Set<JobValueEntity>()
                .Where(x => x.OwnerKind == ownerKind && ((IEnumerable<Guid>)chunk).Contains(x.OwnerId))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    protected async Task DeleteOwnerCheckpointsAsync(
        TDbContext dbContext,
        JobValueOwnerKind ownerKind,
        IReadOnlyCollection<Guid> ownerIds,
        CancellationToken cancellationToken
    )
    {
        if (ownerIds.Count == 0 || !JobValuesMapped())
        {
            return;
        }

        var distinct = ownerIds as Guid[] ?? [.. ownerIds.Distinct()];
        foreach (var chunk in distinct.Chunk(_ValueDeleteBatchSize))
        {
            await dbContext
                .Set<JobValueEntity>()
                .Where(x =>
                    x.OwnerKind == ownerKind
                    && x.ValueKind == JobValueKind.Checkpoint
                    && ((IEnumerable<Guid>)chunk).Contains(x.OwnerId)
                )
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<JobStoredStepResult> _ReadStepValueForProducerAsync(
        TDbContext dbContext,
        Guid producerId,
        JobStatus producerStatus,
        string resultName,
        CancellationToken cancellationToken
    )
    {
        var stored = await dbContext
            .Set<JobValueEntity>()
            .AsNoTracking()
            .Where(x =>
                x.OwnerKind == JobValueOwnerKind.TimeJob
                && x.OwnerId == producerId
                && x.ValueKind == JobValueKind.StepResult
                && x.Name == resultName
            )
            .Select(x => new
            {
                x.Version,
                x.Payload,
                x.SavedAt,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return stored is null
            ? new JobStoredStepResult { Authorized = true, ProducerStatus = producerStatus }
            : new JobStoredStepResult
            {
                Authorized = true,
                ProducerStatus = producerStatus,
                Version = stored.Version,
                Payload = stored.Payload,
                SavedAt = stored.SavedAt,
            };
    }

    private static async Task<bool> _IsStrictPredecessorAsync(
        TDbContext dbContext,
        Guid workflowId,
        Guid? readerParentId,
        Guid candidateAncestorId,
        CancellationToken cancellationToken
    )
    {
        if (readerParentId is null)
        {
            return false;
        }

        if (readerParentId == candidateAncestorId)
        {
            return true;
        }

        // Load only (Id, ParentId) for this workflow in one indexed query so deep chains never pay N round trips.
        var nodes = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.WorkflowId != null && x.WorkflowId == workflowId)
            .Select(x => new { x.Id, x.ParentId })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        var parentById = new Dictionary<Guid, Guid?>(nodes.Length);
        foreach (var node in nodes)
        {
            parentById[node.Id] = node.ParentId;
        }

        var current = readerParentId;
        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && current is { } currentId; hop++)
        {
            if (currentId == candidateAncestorId)
            {
                return true;
            }

            if (!parentById.TryGetValue(currentId, out current))
            {
                return false;
            }
        }

        return false;
    }

    private async Task<TResult> _ExecuteValueReadWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken
    )
    {
        for (var retry = 0; ; retry++)
        {
            ISqlDialect? dialect = null;
            try
            {
                await using var dbContext = await DbContextFactory
                    .CreateDbContextAsync(cancellationToken)
                    .ConfigureAwait(false);
                dialect = JobsSqlDialects.Resolve(dbContext);
                return await read(dbContext, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (retry + 1 < _MaxValueReadDeadlockAttempts
                    && !cancellationToken.IsCancellationRequested
                    && dialect is not null
                    && _IsValueReadDeadlock(dialect, ex)
                )
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static bool _IsValueReadDeadlock(ISqlDialect dialect, Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException dbException && dialect.Classify(dbException) == SqlErrorKind.Deadlock)
            {
                return true;
            }
        }

        return false;
    }
}
