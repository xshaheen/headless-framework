// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Hosting;

namespace Headless.Dashboard.Consul;

internal sealed class ConsulNodeRegistrationService(INodeDiscoveryProvider discoveryProvider) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await discoveryProvider.RegisterNodeAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
