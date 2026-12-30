// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>
/// One autonomous receiver the analyzer watches, the members it flags, and the enlisted receiver on the unit of work
/// that replaces it. Receivers are matched by metadata name so the analyzer references none of their packages; a renamed
/// member silences its rule with no compile error, so the tests check every name here against the real receiver.
/// </summary>
/// <param name="Descriptor">The rule reported for a flagged call.</param>
/// <param name="ReceiverMetadataName">Metadata name of the autonomous receiver type, such as <c>Headless.Messaging.IBus</c>.</param>
/// <param name="Members">Names of the flagged members, matched on interface members and on extension members of the receiver.</param>
/// <param name="Accessor">
/// Name of the unit-of-work extension property that returns the enlisted receiver, such as <c>Outbox</c>.
/// <see langword="null"/> when the flagged members have no enlisted counterpart, so the message can only ask to move the
/// call out of the unit.
/// </param>
/// <param name="EnlistedMetadataName">
/// Metadata name of the type the accessor returns, used to check that a rewritten call binds. <see langword="null"/> when
/// the enlisted call has a different shape, or does not exist, and no fix is offered.
/// </param>
internal sealed record ReceiverRule(
    DiagnosticDescriptor Descriptor,
    string ReceiverMetadataName,
    ImmutableHashSet<string> Members,
    string? Accessor,
    string? EnlistedMetadataName
)
{
    private const string _CommitSuffix = "AndCommitAsync";

    public static ImmutableArray<ReceiverRule> All { get; } =
    [
        // The bus and the queue take only a SignalTopic, and the outbox only a CommittedTopic, so moving the call also
        // changes the topic's declaration, which may be in another project. No fix is offered.
        new(
            DiagnosticDescriptors.OutboxReceiver,
            "Headless.Messaging.IBus",
            ["PublishAsync"],
            "Outbox",
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.OutboxReceiver,
            "Headless.Messaging.IQueue",
            ["EnqueueAsync"],
            "Outbox",
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.JobsReceiver,
            "Headless.Jobs.IJobScheduler",
            [
                "EnqueueAsync",
                "ScheduleAsync",
                "ScheduleAfterAsync",
                "ScheduleRecurringAsync",
                "ScheduleKeyedAsync",
                "ReplaceKeyedAsync",
                "CancelKeyedAsync",
                "SignalAsync",
            ],
            "Jobs",
            "Headless.Jobs.UnitOfWorkJobs"
        ),
        new(
            DiagnosticDescriptors.JobsReceiver,
            "Headless.Jobs.ITimeJobManager",
            ["AddAsync", "AddIdempotentAsync", "AddBatchAsync", "ScheduleKeyedAsync", "CancelKeyedAsync"],
            "TimeJobs",
            "Headless.Jobs.UnitOfWorkTimeJobs"
        ),
        new(
            DiagnosticDescriptors.JobsReceiver,
            "Headless.Jobs.ICronJobManager",
            ["AddAsync", "AddBatchAsync"],
            "CronJobs",
            "Headless.Jobs.UnitOfWorkCronJobs"
        ),
        // The job operations below always commit on their own and have no enlisted counterpart, so the message asks to
        // move the call out of the unit instead of naming a receiver.
        new(
            DiagnosticDescriptors.JobsWithoutTwin,
            "Headless.Jobs.IJobScheduler",
            [
                "CancelAsync",
                "CancelWorkflowAsync",
                "ResumeCompensationAsync",
                "SkipCompensationAsync",
                "ResolveWorkflowAsync",
                "RetryWorkflowAsync",
                "UpsertSchedulePolicyAsync",
                "DeleteSchedulePolicyAsync",
                "PauseCronAsync",
                "ResumeCronAsync",
                "RequeueAsync",
                "RequeueOccurrenceAsync",
                "ErasePayloadsAsync",
            ],
            Accessor: null,
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.JobsWithoutTwin,
            "Headless.Jobs.ITimeJobManager",
            ["UpdateAsync", "DeleteAsync", "UpdateBatchAsync", "DeleteBatchAsync"],
            Accessor: null,
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.JobsWithoutTwin,
            "Headless.Jobs.ICronJobManager",
            ["UpdateAsync", "DeleteAsync", "UpdateBatchAsync", "DeleteBatchAsync"],
            Accessor: null,
            EnlistedMetadataName: null
        ),
        // Each manager write that commits alone is named for it; its enlisted counterpart has the same name without
        // AndCommit.
        new(
            DiagnosticDescriptors.ManagerWrite,
            "Headless.Permissions.IPermissionManager",
            [
                "SetAndCommitAsync",
                "SetVersionedAndCommitAsync",
                "UnsetAndCommitAsync",
                "DeleteAndCommitAsync",
                "DeleteByProviderKeyPrefixAndCommitAsync",
                "GrantToUserAndCommitAsync",
                "RevokeFromUserAndCommitAsync",
                "UnsetForUserAndCommitAsync",
                "GrantToRoleAndCommitAsync",
                "RevokeFromRoleAndCommitAsync",
                "UnsetForRoleAndCommitAsync",
            ],
            "Permissions",
            "Headless.Permissions.UnitOfWorkPermissions"
        ),
        new(
            DiagnosticDescriptors.ManagerWrite,
            "Headless.Settings.ISettingManager",
            [
                "SetAndCommitAsync",
                "SetVersionedAndCommitAsync",
                "UnsetAndCommitAsync",
                "DeleteAndCommitAsync",
                "DeleteByProviderKeyPrefixAndCommitAsync",
                "SetGlobalAndCommitAsync",
                "UnsetGlobalAndCommitAsync",
                "SetAllGlobalAndCommitAsync",
                "SetForTenantAndCommitAsync",
                "UnsetForTenantAndCommitAsync",
                "SetAllForTenantAndCommitAsync",
                "SetForUserAndCommitAsync",
                "UnsetForUserAndCommitAsync",
                "SetAllForUserAndCommitAsync",
            ],
            "Settings",
            "Headless.Settings.UnitOfWorkSettings"
        ),
        new(
            DiagnosticDescriptors.ManagerWrite,
            "Headless.Features.IFeatureManager",
            [
                "SetAndCommitAsync",
                "SetVersionedAndCommitAsync",
                "UnsetAndCommitAsync",
                "DeleteAndCommitAsync",
                "DeleteByProviderKeyPrefixAndCommitAsync",
                "SetForTenantAndCommitAsync",
                "UnsetForTenantAndCommitAsync",
                "SetAllForTenantAndCommitAsync",
                "GrantToTenantAndCommitAsync",
                "RevokeFromTenantAndCommitAsync",
                "DeleteForTenantAndCommitAsync",
                "SetForEditionAndCommitAsync",
                "UnsetForEditionAndCommitAsync",
                "SetAllForEditionAndCommitAsync",
                "GrantToEditionAndCommitAsync",
                "RevokeFromEditionAndCommitAsync",
                "DeleteForEditionAndCommitAsync",
            ],
            "Features",
            "Headless.Features.UnitOfWorkFeatures"
        ),
        // The transaction lock takes an acquire timeout and returns a different handle, so no fix is offered. The
        // multi-key members are extension members of IDistributedLock and IDistributedReadWriteLock;
        // unit.TransactionLocks has matching exclusive, shared, and mixed forms.
        new(
            DiagnosticDescriptors.TransactionLocksReceiver,
            "Headless.DistributedLocks.IDistributedLock",
            ["AcquireAsync", "TryAcquireAsync", "AcquireAllAsync", "TryAcquireAllAsync"],
            "TransactionLocks",
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.TransactionLocksReceiver,
            "Headless.DistributedLocks.IDistributedReadWriteLock",
            [
                "AcquireReadLockAsync",
                "TryAcquireReadLockAsync",
                "AcquireWriteLockAsync",
                "TryAcquireWriteLockAsync",
                "AcquireAllAsync",
                "TryAcquireAllAsync",
                "AcquireAllReadAsync",
                "TryAcquireAllReadAsync",
                "AcquireAllWriteAsync",
                "TryAcquireAllWriteAsync",
            ],
            "TransactionLocks",
            EnlistedMetadataName: null
        ),
        new(
            DiagnosticDescriptors.LeasesReceiver,
            "Headless.Fencing.IFencedLeases",
            ["GrantAsync", "RenewAsync", "SettleAsync", "ReleaseAsync"],
            "Leases",
            "Headless.Fencing.UnitOfWorkLeases"
        ),
        new(
            DiagnosticDescriptors.IdempotencyReceiver,
            "Headless.Idempotency.IIdempotentOperations",
            [
                "AdmitAsync",
                "CompleteAsync",
                "SetRecoveryPointAsync",
                "ReleaseAsync",
                "AddTagAsync",
                "AddTagsAsync",
                "ReplaceResultAsync",
                "ReplaceResultsByTagAsync",
                "ReplaceHttpResponseAsync",
                "ReplaceHttpResponsesByTagAsync",
            ],
            "Idempotency",
            "Headless.Idempotency.UnitOfWorkIdempotency"
        ),
    ];

    /// <summary>
    /// The enlisted receiver's name for a flagged member: the same name, except that a manager write drops the
    /// <c>AndCommit</c> that says it commits alone.
    /// </summary>
    public static string EnlistedMember(string member) =>
        member.EndsWith(_CommitSuffix, StringComparison.Ordinal)
            ? member.Substring(0, member.Length - _CommitSuffix.Length) + "Async"
            : member;
}
