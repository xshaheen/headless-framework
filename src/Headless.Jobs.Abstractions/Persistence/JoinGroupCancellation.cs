// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// The result of <see cref="IJobPersistenceProvider{TTimeJob, TCronJob}.RequestJoinGroupCancellationAsync"/>: whether
/// the cancel recorded anything, and which group rows it ended <c>Cancelled</c>.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct JoinGroupCancellation
{
    /// <summary>Gets a result that recorded nothing.</summary>
    public static JoinGroupCancellation Refused => default;

    /// <summary>
    /// Gets a value indicating whether the call ended a group row or recorded a cancellation request on one.
    /// </summary>
    public bool Accepted { get; init; }

    /// <summary>
    /// Gets the group rows this call moved from Idle to <c>Cancelled</c>. Empty when it only recorded requests on rows
    /// already claimed.
    /// </summary>
    public IReadOnlyList<Guid> CancelledIds
    {
        get => field ?? [];
        init;
    }
}
