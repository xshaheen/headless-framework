// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Outcome of one running-job lease renewal, reporting ownership, durable cancellation, and workflow deadline expiry
/// in a single store round trip.
/// </summary>
/// <param name="Renewed">
/// <see langword="true"/> when the row's lease was slid forward under the claimed generation; <see langword="false"/>
/// when the lease was lost, expired, reclaimed, terminal, or the node no longer owns it.
/// </param>
/// <param name="CancellationRequested">
/// <see langword="true"/> when <paramref name="Renewed"/> is <see langword="true"/> and durable cancellation has been
/// requested on the row; otherwise <see langword="false"/>. Always <see langword="false"/> for cron occurrences.
/// </param>
/// <param name="DeadlineExpired">
/// <see langword="true"/> when <paramref name="Renewed"/> is <see langword="true"/> and the row is a forward workflow
/// member whose workflow deadline has elapsed on the store clock; otherwise <see langword="false"/>.
/// </param>
/// <param name="HasWorkflowDeadline">
/// <see langword="true"/> when <paramref name="Renewed"/> is <see langword="true"/> and the row is a forward workflow
/// member whose workflow declares a deadline (expired or not); otherwise <see langword="false"/>. Lets the executor
/// skip extra retry-time deadline renewals for workflows that have no deadline.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct JobLeaseRenewalResult(
    bool Renewed,
    bool CancellationRequested,
    bool DeadlineExpired,
    bool HasWorkflowDeadline = false
)
{
    /// <summary>
    /// <see langword="true"/> when <see cref="Renewed"/> is <see langword="true"/>, the row has never been attempted,
    /// and it is past its maximum lateness on the store clock; otherwise <see langword="false"/>.
    /// </summary>
    public bool LatenessExpired { get; init; }

    /// <summary>
    /// Creates a renewal result with <see cref="DeadlineExpired"/> and <see cref="HasWorkflowDeadline"/> set to
    /// <see langword="false"/>.
    /// </summary>
#pragma warning disable IDE1006 // Match primary record constructor parameter names so named-argument callers keep compiling.
    public JobLeaseRenewalResult(bool Renewed, bool CancellationRequested)
        : this(Renewed, CancellationRequested, DeadlineExpired: false, HasWorkflowDeadline: false) { }
#pragma warning restore IDE1006

    /// <summary>The lease was not renewed (lost, expired, reclaimed, terminal, or not owned by a live node).</summary>
    public static JobLeaseRenewalResult Lost => default;

    /// <summary>The lease was renewed and neither durable cancellation nor workflow deadline expiry has occurred.</summary>
    public static JobLeaseRenewalResult Active =>
        new(Renewed: true, CancellationRequested: false, DeadlineExpired: false, HasWorkflowDeadline: false);

    /// <summary>The lease was renewed and durable cancellation has been requested for the running job.</summary>
    public static JobLeaseRenewalResult Cancelled =>
        new(Renewed: true, CancellationRequested: true, DeadlineExpired: false, HasWorkflowDeadline: false);

    /// <summary>The lease was renewed and the owning workflow's deadline has elapsed on the store clock.</summary>
    public static JobLeaseRenewalResult Expired =>
        new(Renewed: true, CancellationRequested: false, DeadlineExpired: true, HasWorkflowDeadline: true);

    /// <summary>The lease was renewed, durable cancellation was requested, and the workflow deadline elapsed.</summary>
    public static JobLeaseRenewalResult CancelledAndExpired =>
        new(Renewed: true, CancellationRequested: true, DeadlineExpired: true, HasWorkflowDeadline: true);
}
