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

        if (readAge < TimeSpan.Zero)
        {
            readAge = TimeSpan.Zero;
        }

        var name = duty.Name;
        var self = membership.Identity;
        NodeLivenessSnapshot? selfRow = null;
        var latestBeat = DateTimeOffset.MinValue;
        List<NodeLivenessSnapshot> candidates = [];

        foreach (var row in snapshot)
        {
            if (row.State != NodeLivenessState.Alive)
            {
                continue;
            }

            if (row.LastHeartbeatAt > latestBeat)
            {
                latestBeat = row.LastHeartbeatAt;
            }

            if (!row.DutyAges.ContainsKey(name))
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

        // Estimate current store time without ever comparing two hosts' wall clocks: both the freshest beat in the
        // snapshot plus time since the read and this host's own beat plus elapsed time since it completed are lower
        // bounds on store now, so taking the later one stays non-negative and avoids underestimating peer ages when a
        // non-heartbeat caller refreshes the cached snapshot between beats.
        var anchor = latestBeat + readAge;

        if (membership.TryGetLastAcceptedBeat(selfRow.Identity, out var lastBeatAt))
        {
            var selfBeatElapsed = timeProvider.GetElapsedTime(lastBeatAt);

            if (selfBeatElapsed > TimeSpan.Zero)
            {
                var fromSelfBeat = selfRow.LastHeartbeatAt + selfBeatElapsed;

                if (fromSelfBeat > anchor)
                {
                    anchor = fromSelfBeat;
                }
            }
        }

        var selfName = selfRow.Identity.ToString();
        var selfScore = ClusterDutyRank.Score(name, selfName);
        var rank = 0;
        var freshestAbove = TimeSpan.MaxValue;

        foreach (var row in candidates)
        {
            if (row.Identity == selfRow.Identity)
            {
                continue;
            }

            if (!ClusterDutyRank.Outranks(name, row.Identity, selfName, selfScore))
            {
                continue;
            }

            rank++;

            var anchored = row.DutyAges[name] + (anchor - row.LastHeartbeatAt);

            if (anchored < freshestAbove)
            {
                freshestAbove = anchored;
            }
        }

        if (rank == 0)
        {
            duty.TakingOver = false;

            return true;
        }

        var threshold = duty.TakeoverAfter * rank;

        if (freshestAbove > threshold)
        {
            if (!duty.TakingOver)
            {
                duty.TakingOver = true;
                logger.ClusterDutyTakenOver(name, rank, freshestAbove);
            }

            return true;
        }

        if (duty.TakingOver)
        {
            duty.TakingOver = false;
            logger.ClusterDutyHandedBack(name, rank, freshestAbove);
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
