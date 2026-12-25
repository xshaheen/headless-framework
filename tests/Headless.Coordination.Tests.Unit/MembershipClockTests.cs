// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Which clock a membership built through <c>AddHeadlessCoordination</c> runs on, driven only through the registration
/// API and public membership surface.
/// </summary>
public sealed class MembershipClockTests : TestBase
{
    // The coordination package keeps its real-time clock key internal. Spelling it out keeps this file building against
    // a version without the key, where the fence runs on the app clock and this test fails.
    private const string _RealTimeClockKey = "Headless:Coordination:RealTimeClock";

    [Fact]
    public async Task should_fence_on_real_elapsed_time_when_a_registered_app_clock_is_frozen()
    {
        // given: a host-built node whose registered app clock is a FakeTimeProvider nobody advances
        var appClock = new FakeTimeProvider();
        var realTime = new FakeTimeProvider();
        var fence = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(0.5),
            SuspicionThreshold = TimeSpan.FromSeconds(1.5),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.FromSeconds(1),
            MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly,
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(appClock);
        services.AddKeyedSingleton<TimeProvider>(_RealTimeClockKey, realTime);
        services.AddHeadlessCoordination(setup =>
            setup
                .ConfigureOptions(options =>
                {
                    options.HeartbeatInterval = fence.HeartbeatInterval;
                    options.SuspicionThreshold = fence.SuspicionThreshold;
                    options.DeadThreshold = fence.DeadThreshold;
                    options.SelfFenceMargin = fence.SelfFenceMargin;
                    options.MembershipLostBehavior = fence.MembershipLostBehavior;
                })
                .RegisterExtension(new FakeStoreProviderExtension())
        );
        await using var provider = services.BuildServiceProvider();
        var membership = provider.GetRequiredService<INodeMembership>();
        var hostedServices = provider.GetServices<IHostedService>().ToList();

        // Start the way the host does: StartingAsync arms the self-fence before anything registers. StartAsync alone
        // runs ExecuteAsync on the thread pool, which could arm it only after the clock below has moved.
        foreach (var hostedService in hostedServices)
        {
            if (hostedService is IHostedLifecycleService lifecycle)
            {
                await lifecycle.StartingAsync(AbortToken);
            }

            await hostedService.StartAsync(AbortToken);
        }

        await membership.RegisterAsync(AbortToken);

        // when: real time passes DeadThreshold, after which the store reads the node Dead on its own clock and a peer
        // may take over its work
        realTime.Advance(fence.DeadThreshold);

        // then: the node has stopped acting as a member, so the node and that peer never both own the work
        membership.Identity.Should().BeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeTrue();

        foreach (var hostedService in hostedServices)
        {
            await hostedService.StopAsync(AbortToken);
        }
    }

    private sealed class FakeStoreProviderExtension : ICoordinationProviderOptionsExtension
    {
        public string ProviderName => "Fake";

        public void AddServices(IServiceCollection services)
        {
            services.AddCoordinationCore<FakeMembershipStore>();
        }
    }
}
