// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqliteMembershipFixture>]
public sealed class SqliteMembershipPruneThrottleTests(SqliteMembershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_throttle_the_retention_prune_on_the_registered_clock()
    {
        var cluster = $"cluster-{Guid.NewGuid():N}";
        await using var node = await fixture.CreateNodeAsync(
            cluster,
            "node-a",
            MembershipLostBehavior.StopMembershipOnly,
            schema: null,
            configure: null,
            AbortToken
        );
        await node.Membership.RegisterAsync(AbortToken);

        var options = node.Services.GetRequiredService<IOptions<CoordinationOptions>>();
        var clock = new FakeTimeProvider();
        var store = new RelationalMembershipStore(
            node.Services.GetRequiredService<RelationalCoordinationStorage>(),
            options,
            node.Services.GetRequiredKeyedService<IJsonSerializer>(CoordinationOptions.JsonSerializerServiceKey),
            clock,
            NullLogger<RelationalMembershipStore>.Instance
        );

        // The first read prunes and starts the throttle window.
        (await store.ReadLivenessAsync(AbortToken))
            .Should()
            .ContainSingle();

        // Age the node's rows past retention on the store's clock, so the next prune that runs removes them.
        var retention = options.Value.DeadThreshold + options.Value.DeadRetentionWindow;
        await fixture.ShiftAsync(cluster, "node-a", -(retention + TimeSpan.FromMinutes(1)), AbortToken);

        // A snapshot hides rows past retention whether or not they were pruned, so the stored rows are the evidence.
        clock.Advance(store.MinPruneInterval - TimeSpan.FromSeconds(1));
        await store.ReadLivenessAsync(AbortToken);
        (await fixture.ReadRowsAsync(cluster, AbortToken))
            .Liveness.Should()
            .ContainSingle("the throttle window has not elapsed on the registered clock");

        clock.Advance(TimeSpan.FromSeconds(1));
        await store.ReadLivenessAsync(AbortToken);
        (await fixture.ReadRowsAsync(cluster, AbortToken))
            .Liveness.Should()
            .BeEmpty("the registered clock passed the throttle window, so the read pruned the aged row");
    }
}
