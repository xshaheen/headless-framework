// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Provider;

/// <summary>Runs the shared recovery-decision scenarios against the in-memory provider.</summary>
public sealed class InMemoryCronRecoveryPlannerTests : CronRecoveryPlannerConformanceTests
{
    protected override ICronRecoveryScenarioBackend CreateBackend()
    {
        return new InMemoryCronRecoveryScenarioBackend();
    }
}
