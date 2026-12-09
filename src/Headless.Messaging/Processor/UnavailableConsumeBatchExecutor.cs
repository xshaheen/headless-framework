// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Processor;

/// <summary>
/// Stands in for the batch executor until batch execution ships: it refuses every batch, so a batch consumer's rows are
/// never settled without their handler running. The refused rows stay stored, unleased, and the retry pickup takes them
/// once their dispatch grace runs out.
/// </summary>
internal sealed class UnavailableConsumeBatchExecutor : IConsumeBatchExecutor
{
    public ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(
            $"Consumer '{batch.Descriptor.ResolvedConsumerIdentity}' consumes in batches, and this host has no batch "
                + "executor to run them; its messages stay stored for the retry pickup."
        );
    }
}
