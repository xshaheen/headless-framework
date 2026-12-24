// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Context;
using Headless.Coordination;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests.Coordination;

/// <summary>
/// A drain participant completes inside its own service's stop, as the Jobs scheduler does. The heartbeat must leave
/// only after that, whichever service the host stops first: <c>UsePostgreSql</c> registers coordination after the
/// scheduler, so a sequential stop reaches the heartbeat first.
/// </summary>
public sealed class JobsCoordinationStopOrderTests : TestBase
{
    // Far past the bound on the stop below, so a stop that sits this out fails there.
    private static readonly TimeSpan _ShutdownTimeout = TimeSpan.FromMinutes(10);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task should_leave_after_the_participant_drains_without_waiting_out_the_stop_timeout(
        bool coordinationRegisteredLast,
        bool stopConcurrently
    )
    {
        // given
        var events = new ConcurrentQueue<string>();
        var store = new RecordingMembershipStore(events);
        var draining = new DrainingService(events);
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = _ShutdownTimeout;
            options.ServicesStopConcurrently = stopConcurrently;
        });
        builder.Services.AddSingleton(store);
        builder.Services.AddHeadlessHostIdentity(identity => identity.HostName = "stopping-node");
        builder.Services.AddSingleton<INodeDrainParticipant>(draining);

        if (coordinationRegisteredLast)
        {
            builder.Services.AddHostedService(_ => draining);
            builder.Services.AddHeadlessCoordination(setup =>
                setup.RegisterExtension(new MembershipStoreProviderExtension<RecordingMembershipStore>())
            );
        }
        else
        {
            builder.Services.AddHeadlessCoordination(setup =>
                setup.RegisterExtension(new MembershipStoreProviderExtension<RecordingMembershipStore>())
            );
            builder.Services.AddHostedService(_ => draining);
        }

        using var host = builder.Build();
        await host.StartAsync(AbortToken);
        // The store records the row before the node is a member, and a stop in between withdraws the row undrained.
        await host
            .Services.GetRequiredService<INodeMembership>()
            .WaitForRegistrationAsync(AbortToken)
            .AsTask()
            .Bounded();

        // when
        await host.StopAsync(AbortToken).Bounded();

        // then: drained first, then left once, and the drain ended the wait rather than the stop budget
        draining.DrainWaitCancelled.Should().BeFalse();
        events.Should().Equal("drained", "left");
    }

    /// <summary>Completes its drain only from its own <c>StopAsync</c>, like the Jobs scheduler.</summary>
    private sealed class DrainingService(ConcurrentQueue<string> events) : IHostedService, INodeDrainParticipant
    {
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _drainWaitCancelled;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            events.Enqueue("drained");
            _drained.TrySetResult();

            return Task.CompletedTask;
        }

        /// <summary>Whether the heartbeat gave up on the drain, which it does when its stop budget runs out.</summary>
        public bool DrainWaitCancelled => Volatile.Read(ref _drainWaitCancelled);

        public async Task WaitUntilDrainedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _drained.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _drainWaitCancelled, true);
                throw;
            }
        }
    }

    private sealed class RecordingMembershipStore(ConcurrentQueue<string> events) : IMembershipStore
    {
        private long _generation;

        public ValueTask<NodeIncarnation> AllocateIncarnationAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult(new NodeIncarnation(Interlocked.Increment(ref _generation)));
        }

        public ValueTask<bool> UpsertDescriptorAsync(
            NodeDescriptor descriptor,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> HeartbeatAsync(MembershipHeartbeatRequest heartbeat, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask LeaveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
        {
            events.Enqueue("left");

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<NodeLivenessSnapshot>> ReadLivenessAsync(
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([]);
        }

        public ValueTask<NodeLivenessState?> ReadNodeLivenessAsync(
            NodeIdentity identity,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<NodeLivenessState?>(null);
        }

        public ValueTask<IReadOnlyList<NodeIdentity>> ReadLiveNodesAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyList<NodeIdentity>>([]);
        }
    }
}
