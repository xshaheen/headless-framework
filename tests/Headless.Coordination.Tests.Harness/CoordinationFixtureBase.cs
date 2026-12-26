// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Coordination;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public interface ICoordinationFixture
{
    void ConfigureProvider(IServiceCollection services, HeadlessCoordinationSetupBuilder setup);

    /// <summary>
    /// Reads the store's current instant with the store's own command rather than through the membership store, so a
    /// provider that stamps the wrong clock cannot agree with itself. The value is cut to the precision the provider
    /// stamps a heartbeat with, so a beat taken after this read never falls before it.
    /// </summary>
    Task<DateTimeOffset> ReadStoreClockAsync(CancellationToken cancellationToken);
}

public static class CoordinationFixtureExtensions
{
    // All membership thresholds and the conformance tests' wall-clock sleeps are derived from this single scale.
    // Raising it widens every absolute timing margin uniformly (relative ordering is preserved) so the prune-window
    // assertions don't sit a few milliseconds from a boundary and flake under CI scheduling jitter.
    public const int TimeScale = 4;

    public static TimeSpan HeartbeatInterval => TimeSpan.FromMilliseconds(50 * TimeScale);

    public static TimeSpan SuspicionThreshold => TimeSpan.FromMilliseconds(150 * TimeScale);

    public static TimeSpan DeadThreshold => TimeSpan.FromMilliseconds(300 * TimeScale);

    public static TimeSpan DeadRetentionWindow => TimeSpan.FromMilliseconds(300 * TimeScale);

    // Time at which a dead node's retained state is fully pruned (DeadThreshold + DeadRetentionWindow).
    public static TimeSpan PruneThreshold => DeadThreshold + DeadRetentionWindow;

    // Comfortably inside the dead-but-retained window (between DeadThreshold and PruneThreshold) for "node is dead
    // but its retained state still exists" assertions.
    public static TimeSpan DeadButRetainedWait => (DeadThreshold + PruneThreshold) / 2;

    // Prune threshold of a node made by CreateShortRetentionNodeAsync, for a test that only waits for the node's
    // retained state to pass the threshold and needs nothing from the node in any band on the way. Such a wait has
    // no far edge: a stall of any length only ages the node further, so the threshold can be short.
    public static TimeSpan ShortPruneThreshold => TimeSpan.FromMilliseconds(200);

    // Past ShortPruneThreshold with a 3x margin for the store clock's resolution and for a container clock whose
    // rate differs slightly from the host's.
    public static TimeSpan AfterShortPruneWait => ShortPruneThreshold * 3;

    // The threshold a node with UseSuspectedBandThresholds or UseDeadBandThresholds crosses to reach its state, and a
    // wait past it with the same margin. Neither state has a far edge a run can reach, so a stall of any realistic
    // length only ages the node further into the same state.
    public static TimeSpan BandThreshold => TimeSpan.FromMilliseconds(200);

    public static TimeSpan AfterBandWait => BandThreshold * 3;

    public static async ValueTask<CoordinationNodeHandle> CreateNodeAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        CancellationToken cancellationToken = default
    )
    {
        return await fixture
            .CreateNodeAsync(
                clusterName,
                nodeId,
                MembershipLostBehavior.StopMembershipOnly,
                schema: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a node whose retained state passes the prune threshold <see cref="ShortPruneThreshold"/> after its
    /// last beat. A node that must still be alive when the test reads it comes from
    /// <see cref="CreateLongLivedNodeAsync"/> instead, and one the test reads as suspected or dead-but-retained takes
    /// <see cref="UseSuspectedBandThresholds"/> or <see cref="UseDeadBandThresholds"/>.
    /// </summary>
    public static ValueTask<CoordinationNodeHandle> CreateShortRetentionNodeAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        CancellationToken cancellationToken = default
    )
    {
        return fixture.CreateNodeAsync(
            clusterName,
            nodeId,
            MembershipLostBehavior.StopMembershipOnly,
            schema: null,
            static options =>
            {
                options.HeartbeatInterval = ShortPruneThreshold / 8;
                options.SuspicionThreshold = ShortPruneThreshold / 4;
                options.DeadThreshold = ShortPruneThreshold / 2;
                options.DeadRetentionWindow = ShortPruneThreshold / 2;
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Sets thresholds no realistic stall reaches, for a node that must still be alive, or dead but retained after a
    /// leave, when the test reads it. The store ages a node on its own clock and nothing beats for it here, so under
    /// the default thresholds a pause of <see cref="SuspicionThreshold"/> between two calls drops it from the live set.
    /// </summary>
    public static void UseLongThresholds(CoordinationOptions options)
    {
        options.HeartbeatInterval = TimeSpan.FromSeconds(5);
        options.SuspicionThreshold = TimeSpan.FromMinutes(1);
        options.DeadThreshold = TimeSpan.FromMinutes(2);
        options.DeadRetentionWindow = TimeSpan.FromMinutes(2);
    }

    /// <summary>
    /// Sets thresholds under which a node is suspected once <see cref="AfterBandWait"/> has passed, and stays so.
    /// </summary>
    public static void UseSuspectedBandThresholds(CoordinationOptions options)
    {
        options.HeartbeatInterval = BandThreshold / 4;
        options.SuspicionThreshold = BandThreshold;
        options.DeadThreshold = TimeSpan.FromHours(1);
        options.DeadRetentionWindow = TimeSpan.FromHours(1);
    }

    /// <summary>
    /// Sets thresholds under which a node is dead by beat age, and still retained, once <see cref="AfterBandWait"/> has
    /// passed.
    /// </summary>
    public static void UseDeadBandThresholds(CoordinationOptions options)
    {
        options.HeartbeatInterval = BandThreshold / 8;
        options.SuspicionThreshold = BandThreshold / 2;
        options.DeadThreshold = BandThreshold;
        options.DeadRetentionWindow = TimeSpan.FromHours(1);
    }

    /// <summary>
    /// Creates a node with <see cref="UseLongThresholds"/>, for a test that does not wait for the node to expire.
    /// </summary>
    public static ValueTask<CoordinationNodeHandle> CreateLongLivedNodeAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        CancellationToken cancellationToken = default
    )
    {
        return fixture.CreateNodeAsync(
            clusterName,
            nodeId,
            MembershipLostBehavior.StopMembershipOnly,
            schema: null,
            UseLongThresholds,
            cancellationToken
        );
    }

    /// <summary>
    /// Creates a node whose membership tables live in <paramref name="schema"/> instead of the default. The
    /// caller asserts through the provider's own catalog that the objects landed there. Its thresholds are long, so
    /// the node stays alive without beats however slowly the host runs the test.
    /// </summary>
    public static ValueTask<CoordinationNodeHandle> CreateNodeInSchemaAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        string schema,
        CancellationToken cancellationToken = default
    )
    {
        return fixture.CreateNodeAsync(
            clusterName,
            nodeId,
            MembershipLostBehavior.StopMembershipOnly,
            schema,
            UseLongThresholds,
            cancellationToken
        );
    }

    public static ValueTask<CoordinationNodeHandle> CreateNodeAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        MembershipLostBehavior lostBehavior,
        string? schema = null,
        CancellationToken cancellationToken = default
    )
    {
        return fixture.CreateNodeAsync(clusterName, nodeId, lostBehavior, schema, configure: null, cancellationToken);
    }

    /// <summary>
    /// Creates a node whose <see cref="CoordinationOptions"/> are the defaults above, then adjusted by
    /// <paramref name="configure"/>.
    /// </summary>
    public static async ValueTask<CoordinationNodeHandle> CreateNodeAsync(
        this ICoordinationFixture fixture,
        string clusterName,
        string nodeId,
        MembershipLostBehavior lostBehavior,
        string? schema,
        Action<CoordinationOptions>? configure,
        CancellationToken cancellationToken = default
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var lifetime = new FakeHostApplicationLifetime();
        services.AddSingleton<IHostApplicationLifetime>(lifetime);

        // Several nodes share one process here, so each container names its own host before Coordination
        // (TryAdd) would discover the machine name.
        services.AddHeadlessHostIdentity(options => options.HostName = nodeId);

        services.AddHeadlessCoordination(setup =>
        {
            fixture.ConfigureProvider(services, setup);

            // Conformance tests drive registration and beats by hand; a live heartbeat loop would beat behind their
            // back and its self-fence would stop nodes on its own schedule.
            setup.DisableMembershipHeartbeat();

            if (schema is not null)
            {
                setup.ConfigureStorage(storage => storage.Schema = schema);
            }

            setup.ConfigureOptions(options =>
            {
                options.ClusterName = clusterName;
                options.HeartbeatInterval = HeartbeatInterval;
                options.SuspicionThreshold = SuspicionThreshold;
                options.DeadThreshold = DeadThreshold;
                options.DeadRetentionWindow = DeadRetentionWindow;
                options.MembershipLostBehavior = lostBehavior;
                configure?.Invoke(options);
            });
        });

        // A host start only verifies the schema, so the test host creates it first, as a development host does.
        services.AddDeployStepsOnStartup(o => o.Seed = false);

        var provider = services.BuildServiceProvider();

        foreach (var initializer in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await initializer.StartingAsync(cancellationToken).ConfigureAwait(false);
        }

        return new CoordinationNodeHandle(provider, provider.GetRequiredService<INodeMembership>(), lifetime);
    }
}

public sealed class CoordinationNodeHandle(
    ServiceProvider services,
    INodeMembership membership,
    FakeHostApplicationLifetime lifetime
) : IAsyncDisposable
{
    public INodeMembership Membership { get; } = membership;

    public IServiceProvider Services { get; } = services;

    public FakeHostApplicationLifetime Lifetime { get; } = lifetime;

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync().ConfigureAwait(false);
    }
}
