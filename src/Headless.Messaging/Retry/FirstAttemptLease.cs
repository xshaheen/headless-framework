// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Messaging.Retry;

/// <summary>
/// The lease a row's insert takes for the row's first attempt, so the attempt that follows at once starts without a
/// write of its own.
/// </summary>
/// <remarks>
/// <para>
/// A caller that stores a row and then dispatches it itself puts one on the envelope. A storage that supports it writes
/// the row leased with its first inline attempt reserved, and carries this value onto the message it returns. A storage
/// that does not leaves the returned message without one, and the dispatch takes its lease as for any other row.
/// </para>
/// <para>
/// It lasts <see cref="RetryPolicyOptions.InitialDispatchGrace"/>, not the longer
/// <see cref="RetryPolicyOptions.DispatchTimeout"/>, so a row whose host stops before the attempt starts is recovered as
/// early as an unleased one. An attempt that outlives it renews it to the full length.
/// </para>
/// </remarks>
/// <param name="TakenAt">
/// The clock timestamp read before the insert was sent, so it is never later than the store's own stamp and every
/// estimate of what is left of the lease errs on the short side.
/// </param>
/// <param name="Duration">How long the insert leases the row for.</param>
/// <param name="HasStarted">Whether the attempt the insert reserved has started, so a later one reserves its own.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FirstAttemptLease(long TakenAt, TimeSpan Duration, bool HasStarted = false)
{
    /// <summary>
    /// The shortest lease worth taking. The attempt renews at a third of it, so under a shorter one a store that stalls
    /// for a few seconds would cost a healthy attempt its row.
    /// </summary>
    internal static readonly TimeSpan MinimumDuration = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The lease an insert sent now may take, or <see langword="null"/> when <paramref name="policy"/> makes it too short.
    /// </summary>
    public static FirstAttemptLease? Request(RetryPolicyOptions policy, TimeProvider clock)
    {
        var duration =
            policy.InitialDispatchGrace < policy.DispatchTimeout ? policy.InitialDispatchGrace : policy.DispatchTimeout;

        return duration < MinimumDuration ? null : new FirstAttemptLease(clock.GetTimestamp(), duration);
    }

    /// <summary>
    /// Starts the attempt that <paramref name="message"/>'s insert reserved. <see langword="false"/> when the row waited
    /// so long that the caller must extend its lease first.
    /// </summary>
    public static bool TryStart(MediumMessage message, TimeProvider clock)
    {
        if (message.FirstAttemptLease is not { HasStarted: false } lease || !lease.IsFresh(clock))
        {
            message.FirstAttemptLease = null;
            return false;
        }

        message.FirstAttemptLease = lease with { HasStarted = true };
        return true;
    }

    /// <summary>
    /// Whether less than a third of the lease will have passed after <paramref name="wait"/>, which leaves the attempt
    /// time to renew it and to survive one failed renewal.
    /// </summary>
    public bool IsFresh(TimeProvider clock, TimeSpan wait = default)
    {
        return clock.GetElapsedTime(TakenAt) + wait < Duration / 3;
    }
}
