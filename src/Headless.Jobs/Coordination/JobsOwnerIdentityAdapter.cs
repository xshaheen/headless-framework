// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;

namespace Headless.Jobs.Coordination;

/// <summary>
/// Coordinated owner identity for the durable path: renders the current membership identity as the
/// cluster-qualified <c>cluster/node@incarnation</c> owner tag (<see cref="NodeOwnerTag"/>) and surfaces the local
/// membership-loss token.
/// </summary>
/// <remarks>
/// Keeps the full <c>Headless.Coordination.Abstractions</c> dependency out of the low-level EF persistence
/// layer — the persistence provider and instrumentation depend only on <see cref="IJobsOwnerIdentity"/>,
/// while this single adapter wraps <see cref="INodeMembership"/>. Centralizes the
/// "not-registered / membership-lost" policy so it is not scattered across the stamp sites.
/// </remarks>
internal sealed class JobsOwnerIdentityAdapter(INodeMembership membership, SchedulerOptionsBuilder optionsBuilder)
    : IJobsOwnerIdentity
{
    public string DisplayOwner => membership.GetOwnerTag() ?? optionsBuilder.NodeId;

    public bool TryGetStampOwner([NotNullWhen(true)] out string? owner)
    {
        owner = membership.GetOwnerTag();

        return owner is not null;
    }

    public CancellationToken MembershipLostToken => membership.LocalMembershipLostToken;

    public CancellationToken GetMembershipLostToken(string? claimOwner)
    {
        if (claimOwner is null)
        {
            return membership.LocalMembershipLostToken;
        }

        // Incarnations only move forward, so a token read between two reads of the claim's own identity is that
        // incarnation's token and not the one of a rejoin that landed in between.
        if (_IsLive(claimOwner))
        {
            var token = membership.LocalMembershipLostToken;

            if (_IsLive(claimOwner))
            {
                return token;
            }
        }

        return new CancellationToken(canceled: true);
    }

    public async ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken)
    {
        try
        {
            await membership.WaitForRegistrationAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (InvalidOperationException)
        {
            // The contract's answer for a membership lost for good.
            return false;
        }
    }

    private bool _IsLive(string claimOwner)
    {
        return string.Equals(membership.GetOwnerTag(), claimOwner, StringComparison.Ordinal);
    }
}
