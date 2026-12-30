// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Inserts whole rows. The change marker is always the database's own clock, never the caller's value, because change
/// reads order the whole fleet's writes by it.
/// </summary>
internal static class JobsRowInserts
{
    // SQL Server takes at most 2100 parameters a command, and the widest row binds about 65.
    internal const int MaxRowsPerStatement = 30;

    public static Task InsertTimeJobsAsync(
        this JobsSession session,
        IReadOnlyList<TimeJobEntity> jobs,
        CancellationToken cancellationToken
    )
    {
        return _InsertAsync(session, session.Tables.TimeJobs, jobs, _TimeJobValues, cancellationToken);
    }

    public static Task InsertCronJobsAsync(
        this JobsSession session,
        IReadOnlyList<CronJobEntity> jobs,
        CancellationToken cancellationToken
    )
    {
        return _InsertAsync(session, session.Tables.CronJobs, jobs, _CronJobValues, cancellationToken);
    }

    public static Task InsertCronJobOccurrencesAsync(
        this JobsSession session,
        IReadOnlyList<CronJobOccurrenceEntity> occurrences,
        CancellationToken cancellationToken
    )
    {
        return _InsertAsync(
            session,
            session.Tables.CronJobOccurrences,
            occurrences,
            _CronJobOccurrenceValues,
            cancellationToken
        );
    }

    private static async Task _InsertAsync<TRow>(
        JobsSession session,
        JobsTable table,
        IReadOnlyList<TRow> rows,
        Action<RowValues, TRow> values,
        CancellationToken cancellationToken
    )
    {
        for (var offset = 0; offset < rows.Count; offset += MaxRowsPerStatement)
        {
            var count = Math.Min(MaxRowsPerStatement, rows.Count - offset);
            var tuples = new StringBuilder();
            var parameters = new List<Action<JobsCommand>>();

            for (var index = 0; index < count; index++)
            {
                var row = new RowValues(index, parameters);
                values(row, rows[offset + index]);
                tuples.Append(index == 0 ? "(" : ", (").AppendJoin(", ", row.Placeholders).Append(')');
            }

            await using var command = session.Command($"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES {tuples}");

            foreach (var bind in parameters)
            {
                bind(command);
            }

            await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void _TimeJobValues(RowValues row, TimeJobEntity job)
    {
        row.Guid(job.Id);
        row.Text(JobContract.ValidateName(job.Function));
        row.Text(JobContract.ValidateVersion(job.ContractVersion));
        row.Text(job.CorrelationId);
        row.Text(job.CausationId);
        row.Text(job.Description);
        row.Text(job.InitIdentifier);
        row.Text(job.TenantId);
        row.Text(job.Culture);
        row.Text(job.UICulture);
        row.Instant(job.CreatedAt);
        row.Instant(job.UpdatedAt);
        row.DatabaseNow();
        row.Text(job.BusinessKey);
        row.Text(job.IntentFingerprint);
        row.Text(job.FingerprintAlgorithm);
        row.Int64(job.Generation);
        row.Bool(job.IsCurrentGeneration);
        row.Text(job.TraceParent);
        row.Enum<JobStatus>(job.Status);
        row.Int64(job.Lease.Generation);
        row.Int16((short)job.Lease.State);
        row.Instant(job.Lease.ExpiresAt);
        row.Text(job.Lease.Holder);
        row.Int32(job.Lease.TakeoverCount);
        row.Binary(job.Request);
        row.Instant(job.ScheduledAt);
        row.Instant(job.AuthoredScheduledAt);
        row.Instant(job.ExecutedAt);
        row.Bool(job.CancelRequested);
        row.Instant(job.CancelRequestedAt);
        row.Instant(job.EligibleAt);
        row.Instant(job.IncompatibleBackoffUntil);
        row.Instant(job.AttemptStartedAt);
        row.Enum<NodeDeathPolicy>(job.OnNodeDeath);
        row.Text(job.ExceptionMessage);
        row.Text(job.FailureFingerprint);
        row.Text(job.SkippedReason);
        row.Int64(job.ElapsedMilliseconds);
        row.Double(job.ProgressPercent);
        row.Text(job.ProgressMessage);
        row.Instant(job.ProgressUpdatedAt);
        row.Int32(job.Retries);
        row.Int32(job.RetryCount);
        row.Delays(job.RetryDelays);
        row.Guid(job.ParentId);
        row.Enum(job.RunCondition);
        row.Guid(job.WorkflowId);
        row.Guid(job.JoinId);
        row.Enum(job.JoinPolicy);
        row.Text(job.StepName);
        row.Text(job.ResultName);
        row.Text(job.ResultVersion);
        row.Text(job.DecisionPath);
        row.Strings(job.DeclaredDecisionPaths);
        row.Text(job.SelectedDecisionPath);
        row.Text(job.SignalName);
        row.Text(job.SignalVersion);
        row.Text(job.SignalOccurrence);
        row.Int64(job.WaitTimeoutTicks);
        row.Int64(job.MaxLatenessTicks);
        row.Instant(job.WaitArmedAt);
        row.Bool(job.HasDirectWaitChild);
        row.Bool(job.HasStaticCompensation);
        row.Guid(job.CompensationForStepId);
        row.Int32(job.CompensationOrdinal);
        row.Int32(job.CompensationRound);
        row.Int64(job.CompensationAttemptTimeoutTicks);
        row.Instant(job.RequestedScheduledAt);
        row.Text(job.SchedulePolicyName);
    }

    private static void _CronJobValues(RowValues row, CronJobEntity job)
    {
        row.Guid(job.Id);
        row.Text(JobContract.ValidateName(job.Function));
        row.Text(JobContract.ValidateVersion(job.ContractVersion));
        row.Text(job.CorrelationId);
        row.Text(job.CausationId);
        row.Text(job.Description);
        row.Text(job.InitIdentifier);
        row.Text(job.TenantId);
        row.Text(job.Culture);
        row.Text(job.UICulture);
        row.Instant(job.CreatedAt);
        row.Instant(job.UpdatedAt);
        row.DatabaseNow();
        row.Text(job.Expression);
        row.Text(job.TimeZoneId);
        row.Bool(job.IsPaused);
        row.Int64(job.ScheduleRevision);
        row.Instant(job.ReconciledThrough);
        row.Instant(job.NextDueAt);
        row.Text(job.EvaluationFingerprint);
        row.Int32(job.FingerprintFailureCount);
        row.Instant(job.FingerprintRetryAfter);
        row.Int32(job.MissedRunGraceSeconds);
        row.Enum<MissedRunPolicy>(job.OnMissedRun);
        row.Enum<CronOverlapPolicy>(job.OnOverlap);
        row.Binary(job.Request);
        row.Int32(job.Retries);
        row.Delays(job.RetryDelays);
        row.Enum<NodeDeathPolicy>(job.OnNodeDeath);
        row.Binary(job.WorkflowTemplate);
        row.Text(job.WorkflowTemplateHash);
        row.Text(job.SchedulePolicyName);
        row.Int64(job.SchedulePolicyVersion);
    }

    private static void _CronJobOccurrenceValues(RowValues row, CronJobOccurrenceEntity occurrence)
    {
        row.Guid(occurrence.Id);
        row.Text(JobContract.ValidateName(occurrence.Function));
        row.Text(JobContract.ValidateVersion(occurrence.ContractVersion));
        row.Binary(occurrence.Request);
        row.Text(occurrence.CorrelationId);
        row.Text(occurrence.CausationId);
        row.Text(occurrence.TenantId);
        row.Text(occurrence.Culture);
        row.Text(occurrence.UICulture);
        row.Text(occurrence.TraceParent);
        row.Enum<JobStatus>(occurrence.Status);
        row.Int64(occurrence.Lease.Generation);
        row.Int16((short)occurrence.Lease.State);
        row.Instant(occurrence.Lease.ExpiresAt);
        row.Text(occurrence.Lease.Holder);
        row.Int32(occurrence.Lease.TakeoverCount);
        row.Instant(occurrence.ScheduledAt);
        row.Guid(occurrence.CronJobId);
        row.Instant(occurrence.ExecutedAt);
        row.Enum<NodeDeathPolicy>(occurrence.OnNodeDeath);
        row.Text(occurrence.ExceptionMessage);
        row.Text(occurrence.FailureFingerprint);
        row.Text(occurrence.SkippedReason);
        row.Enum<CronOccurrenceDisposition>(occurrence.Disposition);
        row.Int64(occurrence.ElapsedMilliseconds);
        row.Double(occurrence.ProgressPercent);
        row.Text(occurrence.ProgressMessage);
        row.Instant(occurrence.ProgressUpdatedAt);
        row.Int32(occurrence.RetryCount);
        row.Instant(occurrence.RecoveredFrom);
        row.Instant(occurrence.CreatedAt);
        row.Instant(occurrence.UpdatedAt);
        row.DatabaseNow();
        row.Guid(occurrence.WorkflowInstanceId);
        row.Bool(occurrence.IsWorkflowOccurrence);
    }

    // The placeholders of one row's tuple, with the bindings that fill them once the command exists.
    private sealed class RowValues(int row, List<Action<JobsCommand>> parameters)
    {
        public List<string> Placeholders { get; } = [];

        public void DatabaseNow() => Placeholders.Add(SqlDialectTokens.Now);

        public void Guid(Guid? value) => _Add((command, name) => command.Guid(name, value));

        public void Text(string? value) => _Add((command, name) => command.Text(name, value));

        public void Instant(DateTimeOffset? value) => _Add((command, name) => command.Instant(name, value));

        public void Int16(short value) => _Add((command, name) => command.Set(name, SqlColumnType.Int16, value));

        public void Int32(int? value) => _Add((command, name) => command.Int32(name, value));

        public void Int64(long? value) => _Add((command, name) => command.Int64(name, value));

        public void Double(double? value) => _Add((command, name) => command.Double(name, value));

        public void Bool(bool? value) => _Add((command, name) => command.Bool(name, value));

        public void Binary(byte[]? value) => _Add((command, name) => command.Binary(name, value));

        public void Delays(TimeSpan[]? value) => _Add((command, name) => command.Delays(name, value));

        public void Strings(string[]? value) => _Add((command, name) => command.Strings(name, value));

        public void Enum<TEnum>(TEnum? value)
            where TEnum : struct, System.Enum => _Add((command, name) => command.Enum(name, value));

        private void _Add(Action<JobsCommand, string> bind)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"r{row}c{Placeholders.Count}");
            Placeholders.Add("@" + name);
            parameters.Add(command => bind(command, name));
        }
    }
}
