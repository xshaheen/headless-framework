// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>EF Core mapping of the Jobs time-job table.</summary>
/// <param name="schema">The schema that holds the table.</param>
/// <param name="style">
/// The naming style of the database the model targets: <see cref="StorageNamingStyle.SnakeCase"/> on PostgreSQL and
/// <see cref="StorageNamingStyle.PascalCase"/> elsewhere. Pass <c>HeadlessStorageNaming.ForProvider(Database.ProviderName)</c>
/// so the model matches the names the Jobs runtime expects on that database.
/// </param>
/// <param name="contractCollation">The ordinal collation for the identity columns, or <see langword="null"/>.</param>
/// <param name="providerName">Optional EF Core provider name for provider-specific mappings and value conversions.</param>
public class TimeJobConfigurations<TTimeJob>(
    string schema,
    StorageNamingStyle style,
    string? contractCollation = null,
    string? providerName = null
) : IEntityTypeConfiguration<TTimeJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
{
    internal static readonly ValueConverter<DateTimeOffset?, long?> SqliteNullableUtcTicksConverter = new(
        static value => value.HasValue ? value.Value.UtcTicks : null,
        static ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null
    );

    public void Configure(EntityTypeBuilder<TTimeJob> builder)
    {
        // Scheduler bookkeeping, not business data: an application context that audits by default would otherwise
        // write audit rows for every claim, heartbeat, and sweep.
        builder.ExcludeFromAudit();

        builder
            .Property(x => x.Function)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        builder
            .Property(x => x.ContractVersion)
            .IsRequired()
            .HasMaxLength(JobContract.VersionMaxLength)
            .HasConversion(value => JobContract.ValidateVersion(value), value => value);
        if (contractCollation is not null)
        {
            builder.Property(x => x.Function).UseCollation(contractCollation);
            builder.Property(x => x.ContractVersion).UseCollation(contractCollation);
        }

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.TimeJobs);

        builder.HasKey(x => x.Id).HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));

        // The lease is a fenced row: claims, renewals, and final writes change it only through FencedRows, which
        // fences every write on the generation the claim was granted.
        builder.HasRowLease(x => x.Lease, JobsStorageNaming.LeaseColumns(style));

        // SQL Server materializes datetime2 with DateTimeKind.Unspecified, which the manager reads as scheduler-local
        // time; a read-then-update would then shift the instant by the scheduler zone's offset.
        var nullableUtcDateTimeConverter = new NullableNormalizeDateTimeValueConverter();
        builder.Property(x => x.ScheduledAt).IsRequired(false).HasConversion(nullableUtcDateTimeConverter);
        builder.Property(x => x.AuthoredScheduledAt).IsRequired(false).HasConversion(nullableUtcDateTimeConverter);

        builder.Property(x => x.TenantId).IsRequired(false).HasMaxLength(JobsTenancyOptions.TenantIdMaxLength);
        builder.Property(x => x.Culture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);
        builder.Property(x => x.UICulture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);
        builder.Property(x => x.ProgressMessage).HasMaxLength(JobProgress.MessageMaxLength);
        builder.Property(x => x.TraceParent).HasMaxLength(JobTraceParent.MaxLength);

        builder.Property(x => x.BusinessKey).HasMaxLength(JobKey.MaxLength);
        builder.Property(x => x.IntentFingerprint).HasMaxLength(64);
        builder.Property(x => x.FingerprintAlgorithm).HasMaxLength(16);
        if (contractCollation is not null)
        {
            builder.Property(x => x.BusinessKey).UseCollation(contractCollation);
            builder.Property(x => x.TenantId).UseCollation(contractCollation);
        }

        // Transient schedule-time and computed flags: never columns.
        builder.Ignore(x => x.IsSystemJob);
        builder.Ignore(x => x.IsCompensationJob);

        builder.Property(x => x.CancelRequested).IsRequired().HasDefaultValue(value: false);
        var cancelRequestedAt = builder.Property(x => x.CancelRequestedAt).IsRequired(false);
        var eligibleAt = builder.Property(x => x.EligibleAt).IsRequired(false);
        var incompatibleBackoffUntil = builder.Property(x => x.IncompatibleBackoffUntil).IsRequired(false);
        var attemptStartedAt = builder.Property(x => x.AttemptStartedAt).IsRequired(false);
        if (string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
        {
            cancelRequestedAt.HasConversion(SqliteNullableUtcTicksConverter);
            eligibleAt.HasConversion(SqliteNullableUtcTicksConverter);
            incompatibleBackoffUntil.HasConversion(SqliteNullableUtcTicksConverter);
            attemptStartedAt.HasConversion(SqliteNullableUtcTicksConverter);
        }

        // Persist enums by name (not ordinal) so the stored value is stable and self-describing, and reordering
        // an enum never silently remaps existing rows. Matches Headless.Messaging's StatusName-as-string storage.
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.OnNodeDeath).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.RunCondition).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.JoinPolicy).HasConversion<string>().HasMaxLength(32);
        builder.Property(x => x.WorkflowId).IsRequired(false);
        builder.Property(x => x.StepName).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.ResultName).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.ResultVersion).IsRequired(false).HasMaxLength(JobContract.VersionMaxLength);
        builder.Property(x => x.DecisionPath).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.SelectedDecisionPath).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.DeclaredDecisionPaths).IsRequired(false);
        builder.Property(x => x.SignalName).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.SignalVersion).IsRequired(false).HasMaxLength(JobContract.VersionMaxLength);
        builder.Property(x => x.SignalOccurrence).IsRequired(false).HasMaxLength(JobContract.NameMaxLength);
        builder.Property(x => x.WaitTimeoutTicks).IsRequired(false);
        builder.Property(x => x.WaitArmedAt).IsRequired(false);
        builder.Property(x => x.HasDirectWaitChild).IsRequired().HasDefaultValue(value: false);
        builder.Property(x => x.HasStaticCompensation).IsRequired().HasDefaultValue(value: false);
        builder.Property(x => x.CompensationForStepId).IsRequired(false);
        builder.Property(x => x.CompensationOrdinal).IsRequired(false);
        builder.Property(x => x.CompensationRound).IsRequired(false);
        builder.Property(x => x.CompensationAttemptTimeoutTicks).IsRequired(false);
        if (contractCollation is not null)
        {
            builder.Property(x => x.StepName).UseCollation(contractCollation);
            builder.Property(x => x.ResultName).UseCollation(contractCollation);
            builder.Property(x => x.ResultVersion).UseCollation(contractCollation);
            builder.Property(x => x.DecisionPath).UseCollation(contractCollation);
            builder.Property(x => x.SelectedDecisionPath).UseCollation(contractCollation);
            builder.Property(x => x.SignalName).UseCollation(contractCollation);
            builder.Property(x => x.SignalVersion).UseCollation(contractCollation);
            builder.Property(x => x.SignalOccurrence).UseCollation(contractCollation);
        }

        builder
            .HasOne(x => x.Parent)
            .WithMany(x => x.Children)
            .HasForeignKey(x => x.ParentId)
            .OnDelete(DeleteBehavior.NoAction)
            .HasConstraintName(JobsStorageNaming.Name(style, "FK", table, JobsStorageNaming.TimeJobs, "ParentId"));

        builder.HasIndex("ParentId").HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "ParentId"));

        // The run list pages on (ScheduledAt DESC, Id DESC), and a time range seeks its days. On PostgreSQL and other
        // databases the trailing Status lets counts per status and per day read the index alone. SQL Server omits
        // Status: with READ_COMMITTED_SNAPSHOT off, every claim updates Status and would lock this index entry after
        // the row while the scheduler's peek locks the index entry before the row, deadlocking them.
        var isSqlServer =
            string.Equals(providerName, JobsSqlDialects.SqlServer, StringComparison.Ordinal)
            || (
                providerName is null
                && builder
                    .Metadata.Model.GetAnnotations()
                    .Any(static annotation => annotation.Name.StartsWith("SqlServer:", StringComparison.Ordinal))
            );
        var scheduledAtIndex = isSqlServer
            ? builder.HasIndex("ScheduledAt", "Id")
            : builder.HasIndex("ScheduledAt", "Id", "Status");
        scheduledAtIndex.HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "ScheduledAt", "Id"));

        builder.Property(x => x.FailureFingerprint).HasMaxLength(JobFailureFingerprints.MaxLength);

        // The dashboard's run list sorted by function pages on (Function, Id), so each page seeks instead of sorting.
        builder
            .HasIndex("Function", "Id")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Function", "Id"));

        // The dashboard's Trace view lists every run of one correlation id.
        builder.Property(x => x.CorrelationId).HasMaxLength(CausalScope.IdMaxLength);
        builder
            .HasIndex("CorrelationId")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "CorrelationId"));

        JobsChangeMarkerModelConfiguration.ConfigureColumn(builder, style, table);

        builder.ToTable(table, schema);
        builder.ApplyJobsColumnNaming(style);
    }
}
