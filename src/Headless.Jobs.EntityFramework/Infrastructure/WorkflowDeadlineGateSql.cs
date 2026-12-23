// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Builds the SQL fragment of the workflow deadline gate for every relational claim path: a forward workflow member
/// (excluding undo jobs and the internal completion row) is not claimable once its owning workflow's immutable
/// <c>DeadlineAt</c> has elapsed on the database clock.
/// </summary>
/// <remarks>
/// Mirrors <c>WhereWorkflowDeadlineNotExpired</c> and in-memory <c>_WorkflowDeadlineAllowsClaim</c>. On SQL Server,
/// reading the immutable <c>DeadlineAt</c> column of an already-committed <c>WorkflowInstances</c> row uses
/// <c>WITH (NOLOCK)</c> so an <c>UPDATE</c> taking Level 2 (<c>TimeJobs</c>) locks never takes a Level 1 S-lock on
/// <c>WorkflowInstances</c> under non-RCSI Read Committed, preserving global Level 1 -&gt; Level 2 lock ordering.
/// </remarks>
internal static class WorkflowDeadlineGateSql
{
    /// <summary>
    /// Returns a leading <c>AND (...)</c> clause for a native claim candidate <c>WHERE</c>, using
    /// <see cref="SqlDialectTokens.Now"/>.
    /// </summary>
    public static string Build(
        TimeJobRelationalMapping mapping,
        WorkflowInstanceRelationalMapping? wfMapping,
        string? providerName,
        string? rowAlias = null,
        string? nowExpression = null
    )
    {
        if (wfMapping is null)
        {
            return string.Empty;
        }

        var prefix = string.IsNullOrEmpty(rowAlias) ? string.Empty : rowAlias + ".";
        var nowSql = nowExpression ?? SqlDialectTokens.Now;
        var tableHint = string.Equals(providerName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
            ? "WITH (NOLOCK)"
            : string.Empty;

        return $"""
            AND ({prefix}{mapping.WorkflowId} IS NULL
                 OR {prefix}{mapping.CompensationForStepId} IS NOT NULL
                 OR {prefix}{mapping.Function} = '{JobContract.WorkflowCompletionFunction}'
                 OR NOT EXISTS (
                     SELECT 1
                     FROM {wfMapping.Table} AS wf_dl {tableHint}
                     WHERE wf_dl.{wfMapping.Id} = {prefix}{mapping.WorkflowId}
                       AND wf_dl.{wfMapping.DeadlineAt} IS NOT NULL
                       AND wf_dl.{wfMapping.DeadlineAt} <= {nowSql}
                 ))
            """;
    }

    /// <summary>
    /// Returns a parenthesized SQL predicate (no leading <c>AND</c>) for an inline <see cref="JobsLeaseGrant"/>
    /// condition built against <paramref name="set"/>, or <see langword="null"/> when
    /// <see cref="JobWorkflowInstanceEntity"/> is not mapped in <paramref name="dbContext"/>.
    /// </summary>
    public static string? BuildForRowSet(JobsRowSet set, DbContext dbContext, DateTimeOffset? sqliteStoreNow = null)
    {
        var wfMapping = WorkflowInstanceRelationalMapping.TryCreate(dbContext);
        if (wfMapping is null)
        {
            return null;
        }

        var provider = dbContext.Database.ProviderName;
        var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
        var compCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
        var fnCol = set.Column(nameof(TimeJobEntity.Function));
        var completionParam = set.Parameter(nameof(TimeJobEntity.Function), JobContract.WorkflowCompletionFunction);

        var nowSql =
            !string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal) ? SqlDialectTokens.Now
            : sqliteStoreNow is { } boundNow
                ? set.Parameter<JobWorkflowInstanceEntity>(
                    dbContext,
                    nameof(JobWorkflowInstanceEntity.DeadlineAt),
                    boundNow
                )
            : JobsRowSet
                .For<JobWorkflowInstanceEntity>(dbContext)
                .DatabaseNowSql(nameof(JobWorkflowInstanceEntity.DeadlineAt));

        var tableHint = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
            ? "WITH (NOLOCK)"
            : string.Empty;

        return $"({wfCol} IS NULL OR {compCol} IS NOT NULL OR {fnCol} = {completionParam} OR NOT EXISTS (SELECT 1 FROM {wfMapping.Table} AS wf_dl {tableHint} WHERE wf_dl.{wfMapping.Id} = {wfCol} AND wf_dl.{wfMapping.DeadlineAt} IS NOT NULL AND wf_dl.{wfMapping.DeadlineAt} <= {nowSql}))";
    }
}
