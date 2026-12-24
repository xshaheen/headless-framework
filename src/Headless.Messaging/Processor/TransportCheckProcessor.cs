// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Internal;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Processor;

internal sealed class TransportCheckProcessor(ILogger<TransportCheckProcessor> logger, IConsumerRegister register)
    : IProcessor
{
    // How long the processor waits after one check of the consumers before the next. Settable so a test of recovery
    // behavior can shorten the wait for the check that rebuilds a consumer; the default is the production cadence.
    internal TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    public async Task ProcessAsync(ProcessingContext context)
    {
        Argument.IsNotNull(context);

        context.ThrowIfStopping();

        logger.TransportChecking();

        if (!register.IsHealthy())
        {
            logger.TransportUnhealthy();

            await register.ReStartAsync(cancellationToken: context.CancellationToken).ConfigureAwait(false);
        }
        else
        {
            logger.TransportHealthy();
        }

        await context.WaitAsync(CheckInterval).ConfigureAwait(false);
    }
}
