// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Outcome of one running-job lease renewal, reporting both whether ownership held and whether durable cancellation
/// has been requested in a single store round trip.
/// </summary>
/// <param name="Renewed">
/// <see langword="true"/> when the row's lease was slid forward under the claimed generation; <see langword="false"/>
/// when the lease was lost, expired, reclaimed, terminal, or the node no longer owns it.
/// </param>
/// <param name="CancellationRequested">
/// <see langword="true"/> when <paramref name="Renewed"/> is <see langword="true"/> and durable cancellation has been
/// requested on the row; otherwise <see langword="false"/>. Always <see langword="false"/> for cron occurrences.
/// </param>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct JobLeaseRenewalResult(bool Renewed, bool CancellationRequested)
{
    /// <summary>The lease was not renewed (lost, expired, reclaimed, terminal, or not owned by a live node).</summary>
    public static JobLeaseRenewalResult Lost => default;

    /// <summary>The lease was renewed and no durable cancellation has been requested.</summary>
    public static JobLeaseRenewalResult Active => new(Renewed: true, CancellationRequested: false);

    /// <summary>The lease was renewed and durable cancellation has been requested for the running job.</summary>
    public static JobLeaseRenewalResult Cancelled => new(Renewed: true, CancellationRequested: true);
}
