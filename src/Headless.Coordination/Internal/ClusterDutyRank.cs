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

            var name = candidate.Identity.ToString();
            var score = Score(duty, name);

            if (score > selfScore || (score == selfScore && string.CompareOrdinal(name, selfName) < 0))
            {
                rank++;
            }
        }

        return rank;
    }

    // SHA-256 rather than string.GetHashCode, which is randomized per process and would give each host its own order.
    public static ulong Score(string duty, string identity)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(duty + "\n" + identity));

        return BinaryPrimitives.ReadUInt64BigEndian(hash);
    }
}
