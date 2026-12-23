// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Supplies the current node's owner identity for stamping durable job rows and for logging/telemetry.
/// </summary>
/// <remarks>
/// On the coordinated durable path the owner is the <c>cluster/node@incarnation</c> string allocated by the
/// membership substrate at host start; on the zero-infra in-memory path it falls back to the configured
/// node identifier. The two reads are intentionally split: <see cref="DisplayOwner"/> never throws and is
/// safe on the logging/telemetry hot path, while <see cref="TryGetStampOwner"/> is the authoritative gate
/// that refuses to yield an owner before registration completes or after membership is lost.
/// </remarks>
internal interface IJobsOwnerIdentity
{
    /// <summary>
    /// Best-effort owner label for logging and telemetry. Never throws. Returns the current
    /// <c>cluster/node@incarnation</c> when registered, otherwise a safe fallback (the configured node identifier).
    /// </summary>
    string DisplayOwner { get; }

    /// <summary>
    /// Authoritative stamp gate. Returns <see langword="false"/> when the node identity is not yet
    /// established (registration pending) or has been lost (local membership loss). Callers MUST NOT stamp
    /// durable rows when this returns <see langword="false"/>.
    /// </summary>
    bool TryGetStampOwner([NotNullWhen(true)] out string? owner);

    /// <summary>
    /// Signalled when the current incarnation's membership is lost so processing loops can fail-stop. Equals
    /// <see cref="CancellationToken.None"/> on the non-coordinated in-memory path (never fires). A node that rejoins
    /// gets a new token, so a loop reads this once when it starts and keeps that value.
    /// </summary>
    CancellationToken MembershipLostToken { get; }

    /// <summary>
    /// Gets the loss token of the incarnation that stamped <paramref name="claimOwner"/>: already cancelled when that is
    /// no longer the live one, so a run claimed before a loss never follows the incarnation that rejoined
    /// after it. A run with no recorded owner gets <see cref="MembershipLostToken"/>.
    /// </summary>
    CancellationToken GetMembershipLostToken(string? claimOwner);

    /// <summary>
    /// Waits until the node holds a membership again after a loss. Returns <see langword="false"/> when it never will.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken);
}
