// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>The terminal job statuses as SQL literal lists, matching <c>ChainRunConditionRules.IsTerminal</c>.</summary>
internal static class JobsTerminalStatuses
{
    public static readonly string Succeeded = _List(JobStatus.Succeeded, JobStatus.DueDone);

    public static readonly string All = _List(
        JobStatus.Succeeded,
        JobStatus.DueDone,
        JobStatus.Failed,
        JobStatus.Cancelled,
        JobStatus.Skipped
    );

    private static string _List(params ReadOnlySpan<JobStatus> statuses)
    {
        var literals = new string[statuses.Length];

        for (var i = 0; i < statuses.Length; i++)
        {
            literals[i] = JobsEnumText<JobStatus>.Literal(statuses[i]);
        }

        return string.Join(", ", literals);
    }
}
