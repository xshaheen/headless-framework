// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Processor;

/// <summary>A batch the batcher closed and hands to <see cref="IConsumeBatchExecutor"/>.</summary>
/// <param name="Descriptor">The batch consumer and message type every message of the batch belongs to.</param>
/// <param name="Messages">
/// The admitted rows, oldest first, none of them leased: each still carries what admission gave it, its half-open probe
/// epoch included.
/// </param>
/// <param name="TenantId">
/// The tenant every message names in its envelope, or <see langword="null"/> for messages that name none; a batch never
/// mixes tenants.
/// </param>
/// <param name="Completion">Why the batch closed.</param>
internal sealed record ClosedConsumeBatch(
    ConsumerExecutorDescriptor Descriptor,
    IReadOnlyList<MediumMessage> Messages,
    string? TenantId,
    ConsumeBatchCompletion Completion
);
