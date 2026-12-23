// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Headless.Coordination;

/// <summary>
/// Rendezvous ranking of a duty's candidates: each host scores the pair (duty, node@incarnation) and the highest score
/// holds the duty. Every host computes the same order from the same snapshot, different duties spread across hosts,
/// and a host joining or leaving moves only the duties it would hold or held.
/// </summary>
internal static class ClusterDutyRank
{
    /// <summary>
    /// The node that holds <paramref name="duty"/> in <paramref name="snapshot"/>: the top-ranked alive node that
    /// declares it, or <see langword="null"/> when none does.
    /// </summary>
    public static NodeIdentity? Holder(string duty, IReadOnlyList<NodeLivenessSnapshot> snapshot)
    {
        NodeIdentity? holder = null;
        var holderName = "";
        var holderScore = 0UL;

        foreach (var node in snapshot)
        {
            if (node.State != NodeLivenessState.Alive || !node.DutyAges.ContainsKey(duty))
            {
                continue;
            }

            if (holder is not null && !Outranks(duty, node.Identity, holderName, holderScore))
            {
                continue;
            }

            holder = node.Identity;
            holderName = node.Identity.ToString();
            holderScore = Score(duty, holderName);
        }

        return holder;
    }

    /// <summary>The number of candidates that rank above <paramref name="self"/> for <paramref name="duty"/>.</summary>
    public static int Of(string duty, NodeIdentity self, IReadOnlyList<NodeLivenessSnapshot> candidates)
    {
        var selfName = self.ToString();
        var selfScore = Score(duty, selfName);
        var rank = 0;

        foreach (var candidate in candidates)
        {
            if (candidate.Identity == self)
            {
                continue;
            }

            if (Outranks(duty, candidate.Identity, selfName, selfScore))
            {
                rank++;
            }
        }

        return rank;
    }

    /// <summary>
    /// Returns whether <paramref name="candidate"/> ranks above the host whose formatted identity and score are
    /// <paramref name="selfName"/> and <paramref name="selfScore"/>.
    /// </summary>
    public static bool Outranks(string duty, NodeIdentity candidate, string selfName, ulong selfScore)
    {
        var name = candidate.ToString();
        var score = Score(duty, name);

        return score > selfScore || (score == selfScore && string.CompareOrdinal(name, selfName) < 0);
    }

    // SHA-256 rather than string.GetHashCode, which is randomized per process and would give each host its own order.
    public static ulong Score(string duty, string identity)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(duty + "\n" + identity));

        return BinaryPrimitives.ReadUInt64BigEndian(hash);
    }
}
