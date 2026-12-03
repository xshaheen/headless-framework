// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Dashboard.Consul;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ConsulNodeRegistrationServiceTests : TestBase
{
    [Fact]
    public async Task should_register_current_node_with_stopping_token_when_started()
    {
        // given
        var discoveryProvider = Substitute.For<INodeDiscoveryProvider>();
        var service = new ConsulNodeRegistrationService(discoveryProvider);

        // when
        await service.StartAsync(AbortToken);

        // then - peers find this node only after it registers itself with Consul at startup
        await discoveryProvider.Received(1).RegisterNodeAsync(AbortToken);
    }
}
