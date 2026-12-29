// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>A workflow instance row as the transaction that holds its lock read it.</summary>
internal sealed record LockedWorkflowInstance(
    Guid Id,
    JobWorkflowStatus Status,
    string? TenantId,
    string RootFunction,
    long Revision,
    JobWorkflowEndReason? EndReason,
    int CurrentCompensationRound,
    string? CorrelationId,
    int? RetentionSeconds,
    DateTimeOffset? PurgeAfter,
    DateTimeOffset? DeadlineAt
);
