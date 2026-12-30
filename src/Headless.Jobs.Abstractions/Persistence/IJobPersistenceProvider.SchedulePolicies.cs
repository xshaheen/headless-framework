// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

public partial interface IJobPersistenceProvider
{
    /// <summary>Returns every stored schedule policy and the store's clock.</summary>
    Task<SchedulePolicySnapshot> GetSchedulePoliciesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes schedule policies in one transaction. The provider serializes concurrent changes, reads the current
    /// state, passes it to <paramref name="plan"/>, and writes the returned change atomically. An exception from
    /// <paramref name="plan"/> rolls everything back.
    /// </summary>
    /// <remarks><paramref name="plan"/> is pure: a provider may run it again when it retries the transaction.</remarks>
    Task<SchedulePolicyChange> ChangeSchedulePoliciesAsync(
        Func<SchedulePolicyState, SchedulePolicyChange> plan,
        CancellationToken cancellationToken = default
    );
}
