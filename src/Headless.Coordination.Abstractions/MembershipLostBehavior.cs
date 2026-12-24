// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>Specifies the action taken when the local process loses its membership identity.</summary>
[PublicAPI]
public enum MembershipLostBehavior
{
    /// <summary>
    /// Stops the application host through <c>IHostApplicationLifetime.StopApplication</c>, so the process
    /// terminates and its container or supervisor restarts it with a fresh incarnation. This is the default
    /// and the recommended choice for stateful workloads where continued operation under a lost identity is
    /// unsafe (fail-stop semantics).
    /// </summary>
    StopApplication = 0,

    /// <summary>
    /// Cancels <see cref="INodeMembership.LocalMembershipLostToken"/> and emits the <see cref="LocalMembershipLost"/>
    /// event, without stopping the host process. Use this setting when the process can gracefully shed its
    /// coordination-dependent workload and remain running for unrelated purposes.
    /// </summary>
    StopMembershipOnly = 1,

    /// <summary>
    /// Cancels <see cref="INodeMembership.LocalMembershipLostToken"/> and emits the <see cref="LocalMembershipLost"/>
    /// event, keeps the host running, then registers a higher incarnation once the store answers. The lost incarnation
    /// stays dead, so peers still reclaim its work. Use this setting when the host must survive a store outage longer
    /// than <see cref="CoordinationOptions.DeadThreshold"/> and every ownership-sensitive worker stops on
    /// <see cref="INodeMembership.LocalMembershipLostToken"/> and starts again after
    /// <see cref="INodeMembership.WaitForRegistrationAsync"/>. Only a host that runs the membership heartbeat rejoins on
    /// its own; without it, call <see cref="INodeMembership.RegisterAsync"/>.
    /// </summary>
    Rejoin = 2,
}
