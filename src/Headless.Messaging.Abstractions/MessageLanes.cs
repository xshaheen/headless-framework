// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Identifies which messaging lanes a declared message contract allows: broadcast only (<see cref="Bus"/>),
/// point-to-point only (<see cref="Queue"/>), or both (<see cref="Both"/>).
/// </summary>
/// <remarks>
/// <para>
/// Registration contracts use this type so every <c>Message&lt;T&gt;(name, lanes, version)</c> call explicitly
/// declares its allowed lanes instead of implicitly exposing both. Single-operation runtime APIs, wire headers,
/// and persisted records continue to use <see cref="MessageLane"/>.
/// </para>
/// <para>
/// This enum deliberately has no zero member so <see langword="default"/>(<see cref="MessageLanes"/>) is rejected
/// rather than silently selecting a lane.
/// </para>
/// </remarks>
[Flags]
[PublicAPI]
#pragma warning disable CA1008, RCS1135 // Fix makes the code worse: zero must remain invalid so callers explicitly select at least one lane.
public enum MessageLanes
{
    /// <summary>Broadcast lane only (publish/subscribe via <c>IBus</c>).</summary>
    Bus = 1 << 0,

    /// <summary>Point-to-point lane only (work queue via <c>IQueue</c>).</summary>
    Queue = 1 << 1,

    /// <summary>Both broadcast (<see cref="Bus"/>) and point-to-point (<see cref="Queue"/>) lanes.</summary>
    Both = Bus | Queue,
}
#pragma warning restore CA1008, RCS1135
