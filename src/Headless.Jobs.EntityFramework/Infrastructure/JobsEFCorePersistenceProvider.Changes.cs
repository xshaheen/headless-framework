// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

// Change reads over the ChangedAt marker every write stamps, and the after-commit re-stamp of writes enlisted in a
// caller's unit of work.
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    public Task<DateTimeOffset?> GetLatestChangeMarkerAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                // Index seeks on (ChangedAt, Id); the nullable casts make an empty table read as null.
                DateTimeOffset?[] latest =
                [
                    await dbContext
                        .Set<TTimeJob>()
                        .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, ct)
                        .ConfigureAwait(false),
                    await dbContext
                        .Set<TCronJob>()
                        .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, ct)
                        .ConfigureAwait(false),
                    await dbContext
                        .Set<CronJobOccurrenceEntity<TCronJob>>()
                        .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, ct)
                        .ConfigureAwait(false),
                    _IsWorkflowInstanceMapped(dbContext)
                        ? await dbContext
                            .Set<JobWorkflowInstanceEntity>()
                            .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, ct)
                            .ConfigureAwait(false)
                        : null,
                ];

                // An aggregate bypasses the column's value converter, so the kind is restored here.
                return latest.Max();
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobChange>> ReadChangedRowsAsync(
        JobChangeKind kind,
        DateTimeOffset after,
        DateTimeOffset through,
        JobChangePosition? resumeAfter,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxCount);

        // The keyset arm is added only when the pass has a position, so a pass's first page is a plain range seek.
        var hasPosition = resumeAfter is not null;
        var positionAt = resumeAfter?.ChangedAt ?? default;
        var positionId = resumeAfter?.Id ?? Guid.Empty;

        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
                kind switch
                {
                    JobChangeKind.TimeJob => _PageAsync(
                        _Range(
                                dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob(),
                                after,
                                through,
                                hasPosition,
                                positionAt,
                                positionId
                            )
                            .Select(x => new JobChange
                            {
                                Kind = JobChangeKind.TimeJob,
                                Id = x.Id,
                                ChangedAt = x.ChangedAt,
                            }),
                        maxCount,
                        ct
                    ),
                    JobChangeKind.CronJob => _PageAsync(
                        _Range(
                                dbContext.Set<TCronJob>().AsNoTracking(),
                                after,
                                through,
                                hasPosition,
                                positionAt,
                                positionId
                            )
                            .Select(x => new JobChange
                            {
                                Kind = JobChangeKind.CronJob,
                                Id = x.Id,
                                ChangedAt = x.ChangedAt,
                            }),
                        maxCount,
                        ct
                    ),
                    JobChangeKind.CronJobOccurrence => _PageAsync(
                        _OccurrenceRange(
                                dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking(),
                                after,
                                through,
                                hasPosition,
                                positionAt,
                                positionId
                            )
                            .Select(x => new JobChange
                            {
                                Kind = JobChangeKind.CronJobOccurrence,
                                Id = x.Id,
                                ChangedAt = x.ChangedAt,
                            }),
                        maxCount,
                        ct
                    ),
                    JobChangeKind.Workflow => _IsWorkflowInstanceMapped(dbContext)
                        ? _PageAsync(
                            _WorkflowRange(
                                    dbContext.Set<JobWorkflowInstanceEntity>().AsNoTracking(),
                                    after,
                                    through,
                                    hasPosition,
                                    positionAt,
                                    positionId
                                )
                                .Select(x => new JobChange
                                {
                                    Kind = JobChangeKind.Workflow,
                                    Id = x.Id,
                                    ChangedAt = x.ChangedAt,
                                }),
                            maxCount,
                            ct
                        )
                        : Task.FromResult<IReadOnlyList<JobChange>>([]),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown change kind."),
                },
            cancellationToken
        );
    }

    private static IQueryable<TRow> _Range<TRow>(
        IQueryable<TRow> rows,
        DateTimeOffset lower,
        DateTimeOffset upper,
        bool hasPosition,
        DateTimeOffset positionAt,
        Guid positionId
    )
        where TRow : BaseJobEntity
    {
        var query = rows.Where(x => x.ChangedAt > lower && x.ChangedAt <= upper);

        if (hasPosition)
        {
            query = query.Where(x =>
                x.ChangedAt > positionAt || (x.ChangedAt == positionAt && x.Id.CompareTo(positionId) > 0)
            );
        }

        return query.OrderBy(x => x.ChangedAt).ThenBy(x => x.Id);
    }

    private static IQueryable<CronJobOccurrenceEntity<TCronJob>> _OccurrenceRange(
        IQueryable<CronJobOccurrenceEntity<TCronJob>> rows,
        DateTimeOffset lower,
        DateTimeOffset upper,
        bool hasPosition,
        DateTimeOffset positionAt,
        Guid positionId
    )
    {
        var query = rows.Where(x => x.ChangedAt > lower && x.ChangedAt <= upper);

        if (hasPosition)
        {
            query = query.Where(x =>
                x.ChangedAt > positionAt || (x.ChangedAt == positionAt && x.Id.CompareTo(positionId) > 0)
            );
        }

        return query.OrderBy(x => x.ChangedAt).ThenBy(x => x.Id);
    }

    private static IQueryable<JobWorkflowInstanceEntity> _WorkflowRange(
        IQueryable<JobWorkflowInstanceEntity> rows,
        DateTimeOffset lower,
        DateTimeOffset upper,
        bool hasPosition,
        DateTimeOffset positionAt,
        Guid positionId
    )
    {
        var query = rows.Where(x => x.ChangedAt > lower && x.ChangedAt <= upper);

        if (hasPosition)
        {
            query = query.Where(x =>
                x.ChangedAt > positionAt || (x.ChangedAt == positionAt && x.Id.CompareTo(positionId) > 0)
            );
        }

        return query.OrderBy(x => x.ChangedAt).ThenBy(x => x.Id);
    }

    private static async Task<IReadOnlyList<JobChange>> _PageAsync(
        IQueryable<JobChange> changes,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        return await changes.Take(maxCount).ToArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    // A write enlisted in the caller's transaction was stamped when it ran, which can be long before the caller
    // committed; by then another node's change read may have passed that stamp. Re-stamping after commit, autonomously
    // and in one statement per table, moves the rows to the current end of the change stream.
    async Task ICoordinatedJobWriter<TTimeJob, TCronJob>.RestampChangesAsync(
        JobChangeKind kind,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return;
        }

        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        _ = kind switch
        {
            JobChangeKind.TimeJob => await dbContext
                .RunStatementAsync(
                    ct =>
                        dbContext
                            .Set<TTimeJob>()
                            .Where(x => ids.Contains(x.Id))
                            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct),
                    cancellationToken
                )
                .ConfigureAwait(false),
            JobChangeKind.CronJob => await dbContext
                .RunStatementAsync(
                    ct =>
                        dbContext
                            .Set<TCronJob>()
                            .Where(x => ids.Contains(x.Id))
                            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct),
                    cancellationToken
                )
                .ConfigureAwait(false),
            JobChangeKind.CronJobOccurrence => await dbContext
                .RunStatementAsync(
                    ct =>
                        dbContext
                            .Set<CronJobOccurrenceEntity<TCronJob>>()
                            .Where(x => ids.Contains(x.Id))
                            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct),
                    cancellationToken
                )
                .ConfigureAwait(false),
            JobChangeKind.Workflow => _IsWorkflowInstanceMapped(dbContext)
                ? await dbContext
                    .RunStatementAsync(
                        ct =>
                            dbContext
                                .Set<JobWorkflowInstanceEntity>()
                                .Where(x => ids.Contains(x.Id))
                                .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : 0,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown change kind."),
        };
    }
}
