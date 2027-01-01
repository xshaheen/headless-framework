// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

/// <summary>One handler call of a batch consumer: the batch, the rows behind it, and the scope it runs in.</summary>
/// <param name="Descriptor">The batch consumer and the message type of every member.</param>
/// <param name="Batch">The batch context the handler receives.</param>
/// <param name="Rows">The stored row of each member, in the order of <see cref="ConsumeBatchContext.Messages"/>.</param>
/// <param name="Services">The attempt's scope, which resolves the middleware and the consumer.</param>
internal sealed record ConsumeBatchExecution(
    ConsumerExecutorDescriptor Descriptor,
    ConsumeBatchContext Batch,
    IReadOnlyList<MediumMessage> Rows,
    IServiceProvider Services
)
{
    /// <summary>
    /// The failure of one member as it is recorded, or <see langword="null"/> when the handler did not fail it; read it
    /// once <see cref="IConsumeBatchMiddlewarePipeline.ExecuteAsync"/> returned, when the batch is sealed.
    /// </summary>
    public Exception? FailureOf(ConsumeContext member)
    {
        return Batch.Failures.TryGetValue(member, out var failure) ? failure.Exception : null;
    }
}
