// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Outcome of an on-demand start of a recurring workflow.</summary>
public enum RecurringWorkflowRunNowOutcome
{
    /// <summary>The definition is gone or no longer at the expected revision. Nothing was written.</summary>
    DefinitionChanged = 0,

    /// <summary>The definition forbids overlap and an earlier workflow is unfinished. Nothing was written.</summary>
    Overlap = 1,

    /// <summary>The workflow and its occurrence were written.</summary>
    Started = 2,
}

/// <summary>Result of <see cref="IJobPersistenceProvider.MaterializeRunNowRecurringWorkflowAsync"/>.</summary>
public sealed record RecurringWorkflowRunNowResult
{
    /// <summary>What the call did.</summary>
    public required RecurringWorkflowRunNowOutcome Outcome { get; init; }

    /// <summary>The store instant the occurrence was recorded at, when <see cref="Outcome"/> is <c>Started</c>.</summary>
    public DateTimeOffset? StartedAt { get; init; }
}
