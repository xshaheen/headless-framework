// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Coordination;
using Headless.Coordination.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StackExchange.Redis;

namespace Tests;

[Collection(nameof(RedisMembershipFixture))]
public sealed class RedisMembershipConformanceTests(RedisMembershipFixture fixture)
    : MembershipConformanceTests<RedisMembershipFixture>(fixture)
{
    protected override string ExpectedProviderName => "Redis";

    private readonly RedisMembershipFixture _fixture = fixture;

    /// <summary>
    /// Documents the intentional cross-provider divergence: at the provider-default
    /// <see cref="RedisCoordinationOptions.RedisKnownNodeRetention"/> (7 days), Redis keeps Dead/Left nodes
    /// in the snapshot for the retention window — consumers filter by <see cref="NodeLivenessState"/> — whereas
    /// the relational providers prune shortly after the dead threshold.
    /// </summary>
    [Fact]
    public async Task should_retain_dead_node_in_snapshot_at_default_known_node_retention()
    {
        var cluster = "conformance-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConnectionMultiplexer>(_fixture.ConnectionMultiplexer);
        services.AddHeadlessHostIdentity(options => options.HostName = "node-a");
        services.AddHeadlessCoordination(setup =>
        {
            // Provider-default RedisKnownNodeRetention (7 days), not the fixture's short override.
            setup.UseRedis(static _ => { });
            setup.DisableMembershipHeartbeat();
            setup.ConfigureOptions(options =>
            {
                options.ClusterName = cluster;
                // Mirror the harness thresholds (scaled by TimeScale) so this Redis-only test shares the same
                // explicit wall-clock margins as the shared conformance suite.
                options.HeartbeatInterval = CoordinationFixtureExtensions.HeartbeatInterval;
                options.SuspicionThreshold = CoordinationFixtureExtensions.SuspicionThreshold;
                options.DeadThreshold = CoordinationFixtureExtensions.DeadThreshold;
                options.DeadRetentionWindow = CoordinationFixtureExtensions.DeadRetentionWindow;
                options.MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly;
            });
        });

        await using var provider = services.BuildServiceProvider();

        foreach (var initializer in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await initializer.StartingAsync(AbortToken);
        }

        var membership = provider.GetRequiredService<INodeMembership>();
        var identity = await membership.RegisterAsync(AbortToken);

        // real-wait: Redis TIME ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.DeadButRetainedWait, AbortToken);

        var snapshot = await membership.GetLivenessSnapshotAsync(AbortToken);

        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Dead);
    }
}
