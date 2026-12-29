// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Counts the rows a claim selected and lost to another node, for the claim-conflict metric.</summary>
internal static class JobsClaimConflicts
{
    /// <summary>
    /// The candidates a direct claim was asked for and did not return. A candidate the run filter excludes, or one of a
    /// cluster-limited function, is not counted: the claim may have refused it for a reason other than a lost race.
    /// </summary>
    /// <remarks>
    /// A claim that filled its <see cref="JobsClaimDefaults.MaxClaimBatchSize" /> budget never attempted the candidates
    /// past it, and a row lost to another node was replaced by the next one, so no loss can be told apart from a skip
    /// and none is counted.
    /// </remarks>
    public static int CountLost<TClaimed>(
        IEnumerable<TimeJobEntity> candidates,
        IReadOnlyDictionary<Guid, TClaimed> claimed,
        JobsRunFilter runFilter,
        JobsClusterConcurrency clusterConcurrency
    )
    {
        if (claimed.Count >= JobsClaimDefaults.MaxClaimBatchSize)
        {
            return 0;
        }

        return candidates
            .DistinctBy(static x => x.Id)
            .Count(x =>
                !claimed.ContainsKey(x.Id) && runFilter.Allows(x.Function) && !clusterConcurrency.IsLimited(x.Function)
            );
    }
}
