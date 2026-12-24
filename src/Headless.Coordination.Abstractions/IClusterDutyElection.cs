// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// Elects one host of the cluster to run each periodic maintenance duty, such as a cleanup sweep that every host could
/// run against the same shared store but only one needs to.
/// </summary>
/// <remarks>
/// <para>
/// With <c>AddHeadlessCoordination</c> and its membership heartbeat, each host publishes how long ago every duty it
/// declared last made progress, and the hosts that declare a duty rank themselves by a stable hash of the duty name and
/// their node identity. The top-ranked host runs the duty. The host at rank <c>r</c> runs it too once the freshest
/// progress published by candidates ranked above it is older than <c>r × (2 × interval + DeadThreshold)</c>, so a host
/// whose duty loop hangs while its heartbeat continues is replaced within
/// <c>2 × interval + DeadThreshold + HeartbeatInterval + interval</c> and the standby keeps running at
/// <c>interval</c> until a higher-ranked host progresses again. A host that stops heartbeating leaves the
/// candidates once the store reads it as suspected, and the next host takes over within
/// <c>SuspicionThreshold + HeartbeatInterval + interval</c>.
/// </para>
/// <para>
/// Without Coordination, with the membership heartbeat disabled, or while this host's latest liveness read is older
/// than <c>DeadThreshold</c>, every host runs every duty, as <see cref="LocalClusterDutyElection"/> does.
/// </para>
/// </remarks>
[PublicAPI]
public interface IClusterDutyElection
{
    /// <summary>Declares that this host can run <paramref name="name"/> every <paramref name="interval"/>.</summary>
    /// <param name="name">
    /// The duty name, shared by every host that runs the same duty against the same store. Non-empty, without leading
    /// or trailing white space, and at most 200 characters.
    /// </param>
    /// <param name="interval">How often the duty runs on the host that holds it.</param>
    /// <returns>
    /// The handle the duty loop asks before each run and reports progress through. Dispose it to withdraw this host
    /// from the duty.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, padded, or too long.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="name"/> is already declared on this election and its handle is not disposed.
    /// </exception>
    IClusterDuty Declare(string name, TimeSpan interval);
}
