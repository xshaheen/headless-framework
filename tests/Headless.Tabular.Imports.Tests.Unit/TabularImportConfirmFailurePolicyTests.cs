// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>The confirm job retries a failure that leaves the import confirming, and only that.</summary>
public sealed class TabularImportConfirmFailurePolicyTests : TestBase
{
    [Fact]
    public void should_keep_retrying_past_the_default_lease_when_every_delay_is_as_short_as_jitter_allows()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when
        var shortestSpan = Enumerable
            .Range(1, policy.DelayedRetries)
            .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + policy.GetDelayedRetryDelay(attempt, new LowestRandom()));

        // then
        shortestSpan.Should().BeGreaterThan(new TabularImportsOptions().ConfirmLeaseDuration);
    }

    [Fact]
    public void should_retry_when_the_failure_leaves_the_import_confirming()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when / then
        policy.ShouldFail(new TimeoutException()).Should().BeFalse();
        policy.ShouldFail(new InvalidOperationException("No handler registered on this host.")).Should().BeFalse();
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportLeaseConflict("import-1")))
            .Should()
            .BeFalse();
    }

    [Fact]
    public void should_not_retry_when_the_import_is_settled_or_missing()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when / then
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportBlobMissing("import-1")))
            .Should()
            .BeTrue();
        policy.ShouldFail(new TabularException(TabularImportsErrors.TabularImportNotFound())).Should().BeTrue();
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportHandlerNotFound("items")))
            .Should()
            .BeTrue();
    }

    private sealed class LowestRandom : Random
    {
        public override double NextDouble() => 0;
    }
}
