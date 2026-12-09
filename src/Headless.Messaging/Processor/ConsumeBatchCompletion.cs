// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Processor;

/// <summary>
/// Why a batch closed and went to its consumer. The set is closed, so a span or a log can carry it without growing an
/// unbounded dimension.
/// </summary>
internal enum ConsumeBatchCompletion
{
    /// <summary>The batch reached its consumer's maximum size.</summary>
    Size,

    /// <summary>The consumer's maximum wait passed since the batch's first message arrived.</summary>
    Time,

    /// <summary>
    /// The consumer's buffer filled with no batch ready to free room, so its oldest open batch closed early.
    /// </summary>
    Pressure,

    /// <summary>
    /// The message carries the consumer's half-open circuit probe, so it skipped the wait and runs alone at once.
    /// </summary>
    HalfOpen,

    /// <summary>The host is stopping, so every open batch closed without waiting for its window.</summary>
    Shutdown,
}
