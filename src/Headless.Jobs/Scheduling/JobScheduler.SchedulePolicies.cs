// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

internal sealed partial class JobScheduler
{
    private SchedulePolicyWriter? PolicyWriter { get; }

    public Task<SchedulePolicy> UpsertSchedulePolicyAsync(
        SchedulePolicy policy,
        CancellationToken cancellationToken = default
    )
    {
        return _RequirePolicyWriter().UpsertAsync(policy, cancellationToken);
    }

    public Task<bool> DeleteSchedulePolicyAsync(string name, CancellationToken cancellationToken = default)
    {
        return _RequirePolicyWriter().DeleteAsync(name, cancellationToken);
    }

    private SchedulePolicyWriter _RequirePolicyWriter()
    {
        return PolicyWriter ?? throw new NotSupportedException("This scheduler has no persistence provider.");
    }
}
