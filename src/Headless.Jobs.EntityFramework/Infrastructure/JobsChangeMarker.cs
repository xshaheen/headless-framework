// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// The change marker every write to a Jobs row stamps, so a change read on any node sees the row.
/// </summary>
internal static class JobsChangeMarker
{
    internal const string SqliteClockFormat = "%Y-%m-%d %H:%M:%f";
    internal const string SqliteTickModifier = "+0.001 seconds";
    internal const string SqliteNowRawSql = "strftime('%Y-%m-%d %H:%M:%f', 'now')";
    internal const string SqliteNowSql = "rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', 'now'), '0'), '.')";
    internal const string SqliteInsertDefaultSql = "(" + SqliteNowSql + ")";

    // DbFunction translation runs after EF Core's type-mapping pass, so inner string functions carry their own mapping.
    private static readonly StringTypeMapping _SqliteTextMapping = new("TEXT", DbType.String);

    /// <summary>
    /// Renders the canonical monotonic SQLite <c>ChangedAt</c> expression: the later of SQLite <c>'now'</c> and
    /// <paramref name="columnSql"/> plus one millisecond, with trailing fractional zeros and a trailing decimal point
    /// trimmed so lexicographical text order matches chronological order.
    /// </summary>
    internal static string SqliteNextSql(string columnSql) =>
        $"rtrim(rtrim(max({SqliteNowRawSql}, strftime('{SqliteClockFormat}', {columnSql}, '{SqliteTickModifier}')), '0'), '.')";

    /// <summary>
    /// Builds the EF Core SQL expression equivalent of <see cref="SqliteNextSql"/> for <see cref="Next"/>.
    /// </summary>
    internal static SqlExpression TranslateSqliteNext(SqlExpression previous, RelationalTypeMapping? mapping)
    {
        var nowRaw = new SqlFragmentExpression(SqliteNowRawSql, typeof(string), _SqliteTextMapping);
        var nextRaw = new SqlFunctionExpression(
            "strftime",
            [
                new SqlFragmentExpression($"'{SqliteClockFormat}'", typeof(string), _SqliteTextMapping),
                previous,
                new SqlFragmentExpression($"'{SqliteTickModifier}'", typeof(string), _SqliteTextMapping),
            ],
            nullable: true,
            argumentsPropagateNullability: [false, true, false],
            typeof(string),
            _SqliteTextMapping
        );
        var later = new SqlFunctionExpression(
            "max",
            [nowRaw, nextRaw],
            nullable: true,
            argumentsPropagateNullability: [true, true],
            typeof(string),
            _SqliteTextMapping
        );
        var trimmedZeros = new SqlFunctionExpression(
            "rtrim",
            [later, new SqlFragmentExpression("'0'", typeof(string), _SqliteTextMapping)],
            nullable: true,
            argumentsPropagateNullability: [true, false],
            typeof(string),
            _SqliteTextMapping
        );

        return new SqlFunctionExpression(
            "rtrim",
            [trimmedZeros, new SqlFragmentExpression("'.'", typeof(string), _SqliteTextMapping)],
            nullable: true,
            argumentsPropagateNullability: [true, false],
            typeof(DateTimeOffset),
            mapping
        );
    }

    /// <summary>
    /// The row's next change marker: the later of the database statement clock and <paramref name="previous"/> plus
    /// one tick of the column's precision. Translated by the database (see <c>JobsChangeMarkerModelConfiguration</c>);
    /// never evaluated in process.
    /// </summary>
    /// <exception cref="InvalidOperationException">Always, when called outside a query.</exception>
    public static DateTimeOffset Next(DateTimeOffset previous)
    {
        throw new InvalidOperationException(
            $"{nameof(JobsChangeMarker)}.{nameof(Next)} is translated by the database and cannot run in process "
                + $"(previous marker {previous:O})."
        );
    }

    /// <summary>Chains the change-marker stamp onto an update's setters.</summary>
    internal static UpdateSettersBuilder<TEntity> SetChangedAt<TEntity>(this UpdateSettersBuilder<TEntity> setters)
        where TEntity : BaseJobEntity
    {
        return setters.SetProperty(x => x.ChangedAt, x => Next(x.ChangedAt));
    }

    /// <summary>Chains the change-marker stamp onto a cron occurrence update's setters.</summary>
    internal static UpdateSettersBuilder<CronJobOccurrenceEntity<TCronJob>> SetChangedAt<TCronJob>(
        this UpdateSettersBuilder<CronJobOccurrenceEntity<TCronJob>> setters
    )
        where TCronJob : CronJobEntity
    {
        return setters.SetProperty(x => x.ChangedAt, x => Next(x.ChangedAt));
    }

    /// <summary>Chains the change-marker stamp onto a workflow instance update's setters.</summary>
    internal static UpdateSettersBuilder<JobWorkflowInstanceEntity> SetChangedAt(
        this UpdateSettersBuilder<JobWorkflowInstanceEntity> setters
    )
    {
        return setters.SetProperty(x => x.ChangedAt, x => Next(x.ChangedAt));
    }

    /// <summary>
    /// Saves <paramref name="dbContext"/>'s tracked changes, then stamps the change marker of every Jobs row the save
    /// updated.
    /// </summary>
    /// <remarks>
    /// The model never writes the marker from a tracked entity (an insert takes the column default), so a tracked
    /// update leaves it unchanged; the follow-up statement runs on the same connection and transaction as the save.
    /// </remarks>
    internal static async Task<int> SaveChangesAndStampAsync<TTimeJob, TCronJob>(
        this DbContext dbContext,
        CancellationToken cancellationToken
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
        where TCronJob : CronJobEntity, new()
    {
        List<Guid>? timeJobs = null;
        List<Guid>? cronJobs = null;
        List<Guid>? occurrences = null;
        List<Guid>? workflowInstances = null;

        foreach (var entry in dbContext.ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Modified)
            {
                continue;
            }

            switch (entry.Entity)
            {
                case TTimeJob timeJob:
                    (timeJobs ??= []).Add(timeJob.Id);
                    break;
                case TCronJob cronJob:
                    (cronJobs ??= []).Add(cronJob.Id);
                    break;
                case CronJobOccurrenceEntity<TCronJob> occurrence:
                    (occurrences ??= []).Add(occurrence.Id);
                    break;
                case JobWorkflowInstanceEntity instance:
                    (workflowInstances ??= []).Add(instance.Id);
                    break;
            }
        }

        int affected;

        // A schedule that joins no unit commits alone by contract, so a consumer on a raw-connection inbox may still
        // schedule a job when the store runs on the application's own context.
        using (RawInboxAttempt.ExemptStoreSave())
        {
            // The single-argument overload, so an application context that overrides only that overload still runs its
            // save pipeline.
            affected = await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (timeJobs is not null)
        {
            await dbContext
                .Set<TTimeJob>()
                .Where(x => timeJobs.Contains(x.Id))
                .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
                .ConfigureAwait(false);
        }

        if (cronJobs is not null)
        {
            await dbContext
                .Set<TCronJob>()
                .Where(x => cronJobs.Contains(x.Id))
                .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
                .ConfigureAwait(false);
        }

        if (occurrences is not null)
        {
            await dbContext
                .Set<CronJobOccurrenceEntity<TCronJob>>()
                .Where(x => occurrences.Contains(x.Id))
                .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
                .ConfigureAwait(false);
        }

        if (workflowInstances is not null)
        {
            await dbContext
                .Set<JobWorkflowInstanceEntity>()
                .Where(x => workflowInstances.Contains(x.Id))
                .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
                .ConfigureAwait(false);
        }

        return affected;
    }
}
