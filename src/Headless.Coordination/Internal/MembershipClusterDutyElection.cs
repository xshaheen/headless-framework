// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;

namespace Headless.Coordination;

/// <summary>
/// The cluster-wide <see cref="IClusterDutyElection"/>: decides each run from the liveness snapshot the membership
/// heartbeat already reads, so asking costs no store round trip.
/// </summary>
/// <param name="heartbeatEnabled">
/// Whether this host runs the membership heartbeat. Without it the host never publishes its duties, while any other
/// snapshot reader could keep the cached read fresh, so it must run every duty instead of trusting that read.
/// </param>
internal sealed class MembershipClusterDutyElection(
    ClusterDutyRegistry registry,
    MembershipService membership,
    CoordinationOptions options,
    TimeProvider timeProvider,
    bool heartbeatEnabled,
    ILogger<MembershipClusterDutyElection> logger
) : IClusterDutyElection
{
    public IClusterDuty Declare(string name, TimeSpan interval)
    {
        ClusterDutyArguments.Validate(name, interval);

        var takeoverAfter = interval + interval + options.DeadThreshold;

        // A duty that never made progress publishes an age of at least one takeover window. A host joining while the
        // holder is hung would otherwise publish an age near zero and hold the takeover back by one more window.
        var registration = registry.Add(name, initialAge: takeoverAfter);

        return new ElectedDuty(this, registration, takeoverAfter);
    }

    private bool _ShouldRun(ElectedDuty duty)
    {
        if (!heartbeatEnabled || !membership.TryGetLatestLivenessRead(out var snapshot, out var readStartedAt))
        {
            return true;
        }

        // A read this old may predate a holder's death or this host's own fencing; sweeping twice is safe, missing a
        // sweep is not.
        var readAge = timeProvider.GetElapsedTime(readStartedAt);

        if (readAge > options.DeadThreshold)
        {
            return true;
        }

        var name = duty.Name;
        var self = membership.Identity;
        NodeLivenessSnapshot? selfRow = null;
        List<NodeLivenessSnapshot> candidates = [];

        foreach (var row in snapshot)
        {
            if (row.State != NodeLivenessState.Alive || !row.DutyAges.ContainsKey(name))
            {
                continue;
            }

            candidates.Add(row);

            if (row.Identity == self)
            {
                selfRow = row;
            }
        }

        if (candidates.Count == 0)
        {
            return true;
        }

        // The candidates own the duty and take it over from each other; a host that has not published it yet, or that
        // the store reads as suspected, joins them on its next accepted beat.
        if (selfRow is null)
        {
            logger.ClusterDutyNotCandidate(name);

            return false;
        }

        var rank = ClusterDutyRank.Of(name, selfRow.Identity, candidates);

        if (rank == 0)
        {
            duty.TakingOver = false;

            return true;
        }

        // Every other candidate's age is anchored to this host's beat through the two store-clock stamps from the same
        // read, then advanced by the time since the read, so no host's wall clock is compared with another's.
        var freshestOther = TimeSpan.MaxValue;

        foreach (var row in candidates)
        {
            if (row.Identity == selfRow.Identity)
            {
                continue;
            }

            var anchored = row.DutyAges[name] + (selfRow.LastHeartbeatAt - row.LastHeartbeatAt) + readAge;

            if (anchored < freshestOther)
            {
                freshestOther = anchored;
            }
        }

        var ownAge = duty.Registration.Age;
        var freshest = ownAge < freshestOther ? ownAge : freshestOther;
        var threshold = duty.TakeoverAfter * rank;

        if (freshest > threshold)
        {
            duty.TakingOver = true;
            logger.ClusterDutyTakenOver(name, rank, freshest);

            return true;
        }

        // Only another candidate's progress ends a takeover; this host's own recent run keeps it the standby.
        if (duty.TakingOver && freshestOther <= threshold)
        {
            duty.TakingOver = false;
            logger.ClusterDutyHandedBack(name, rank, freshestOther);
        }
        else
        {
            logger.ClusterDutySkipped(name, rank);
        }

        return false;
    }

    private void _Withdraw(ClusterDutyRegistry.Registration registration)
    {
        registry.Remove(registration);
    }

    private sealed class ElectedDuty(
        MembershipClusterDutyElection election,
        ClusterDutyRegistry.Registration registration,
        TimeSpan takeoverAfter
    ) : IClusterDuty
    {
        private volatile bool _disposed;

        public string Name => registration.Name;

        public ClusterDutyRegistry.Registration Registration => registration;

        public TimeSpan TakeoverAfter => takeoverAfter;

        // Read and written only from ShouldRun, which one duty loop calls at a time.
        public bool TakingOver { get; set; }

        public bool ShouldRun()
        {
            Ensure.NotDisposed(_disposed, this);

            return election._ShouldRun(this);
        }

        public void RecordProgress()
        {
            registration.RecordProgress();
        }

        public void Dispose()
        {
            _disposed = true;
            election._Withdraw(registration);
        }
    }
}
