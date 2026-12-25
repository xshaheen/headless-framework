// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs;

/// <summary>The cron-occurrence indexes whose filters name a column.</summary>
/// <remarks>
/// A filter is SQL text, so it does not follow a column a consumer renames after the Jobs configuration ran. The entity
/// configuration declares these indexes with the default column name, and every model-finalizing path restates them
/// from the final column name once the consumer's mappings have settled. On PostgreSQL the cron insert's
/// <c>ON CONFLICT</c> predicate must match the unique index's predicate, so a stale name there breaks every insert.
/// </remarks>
internal static class JobsOccurrenceModelConfiguration
{
    /// <summary>Restates the status filters of <paramref name="occurrenceType"/> from its final column names.</summary>
    internal static void Configure(ModelBuilder builder, Type? occurrenceType, DbContext context)
    {
        if (occurrenceType is null)
        {
            return;
        }

        var entity = builder.Entity(occurrenceType);
        var table = StoreObjectIdentifier.Table(entity.Metadata.GetTableName()!, entity.Metadata.GetSchema());
        var status = entity.Metadata.FindProperty(nameof(CronJobOccurrenceEntity<>.Status))!.GetColumnName(table)!;

        var executedAt = entity
            .Metadata.FindProperty(nameof(CronJobOccurrenceEntity<>.ExecutedAt))!
            .GetColumnName(table)!;
        var fingerprint = entity
            .Metadata.FindProperty(nameof(CronJobOccurrenceEntity<>.FailureFingerprint))!
            .GetColumnName(table)!;
        var sql = context.GetService<ISqlGenerationHelper>();

        ConfigureStatusIndexes(
            entity,
            JobsStorageNaming.StyleOf(context),
            sql.DelimitIdentifier(status),
            sql.DelimitIdentifier(executedAt),
            sql.DelimitIdentifier(fingerprint)
        );
    }

    /// <summary>
    /// Declares the filtered indexes over the delimited columns <paramref name="status"/>,
    /// <paramref name="executedAt"/>, and <paramref name="fingerprint"/>.
    /// </summary>
    internal static void ConfigureStatusIndexes(
        EntityTypeBuilder builder,
        StorageNamingStyle style,
        string status,
        string executedAt,
        string fingerprint
    )
    {
        // Named after the default table rather than its final mapping, so the names stay the same whichever path
        // declared the index last.
        var table = JobsStorageNaming.Table(style, JobsStorageNaming.CronJobOccurrences);

        // The peek and every claim filter to the not-yet-started rows and read them in (ExecutionTime, Id) order. Filtered
        // to those rows, the index stays the size of the backlog instead of the whole history, and the scan reads it in
        // order and stops at its page instead of skipping past every finished row.
        builder
            .HasIndex(nameof(CronJobOccurrenceEntity<>.ExecutionTime), nameof(CronJobOccurrenceEntity<>.Id))
            .HasFilter($"{status} IN ('Idle', 'Queued')")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "ExecutionTime", "Id", "Claimable"));

        // One live occurrence per definition and instant; finished rows drop out so a rerun can take the instant again.
        builder
            .HasIndex(nameof(CronJobOccurrenceEntity<>.CronJobId), nameof(CronJobOccurrenceEntity<>.ExecutionTime))
            .IsUnique()
            .HasFilter($"{status} IN ('Idle', 'Queued', 'InProgress')")
            .HasDatabaseName(JobsStorageNaming.Name(style, "UQ", table, "CronJobId", "ExecutionTime"));

        // The retention sweep reads one finished status at a time, oldest finish first. Unfinished rows carry no finish
        // instant, so they stay out of it.
        builder
            .HasIndex(
                nameof(CronJobOccurrenceEntity<>.Status),
                nameof(CronJobOccurrenceEntity<>.ExecutedAt),
                nameof(CronJobOccurrenceEntity<>.Id)
            )
            .HasFilter($"{executedAt} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Retention"));

        // The stalled sweep and the dashboard's lists and counts by status. The succeeded rows, most of the table, stay
        // out, so an occurrence that succeeds leaves the index instead of moving inside it. SQL Server uses the index only
        // for a status it can read as a literal in the statement.
        builder
            .HasIndex(nameof(CronJobOccurrenceEntity<>.Status), nameof(CronJobOccurrenceEntity<>.ExecutionTime))
            .HasFilter($"{status} <> '{nameof(JobStatus.Succeeded)}'")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Status", "ExecutionTime"));

        // Failures group by cause per function: the dashboard counts and lists failed runs by this key. Only a failure
        // has a fingerprint, so an occurrence that never failed adds nothing.
        builder
            .HasIndex(
                nameof(CronJobOccurrenceEntity<>.Function),
                nameof(CronJobOccurrenceEntity<>.FailureFingerprint),
                nameof(CronJobOccurrenceEntity<>.Status)
            )
            .HasFilter($"{fingerprint} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Function", "FailureFingerprint", "Status"));
    }
}
