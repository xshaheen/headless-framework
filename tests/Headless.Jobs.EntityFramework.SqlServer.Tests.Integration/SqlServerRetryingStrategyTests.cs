// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>
/// The default fixture with the store's retrying execution strategy enabled, for the suites that inject a transient
/// fault and so replay under it. Every other suite runs once, on the default fixture, whose
/// <see cref="StrategyOwnedTransactions" /> refuses what a retrying strategy would refuse.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerRetryingStrategyFixture
    : SqlServerJobsCoordinationFixture,
        ICollectionFixture<SqlServerRetryingStrategyFixture>
{
    public override void ConfigureStore(DbContextOptionsBuilder db) => ConfigureRetryingStore(db);
}

[Collection<SqlServerRetryingStrategyFixture>]
public sealed class SqlServerRetryingClaimRetryConformanceTests(SqlServerRetryingStrategyFixture fixture)
    : SqlServerClaimRetryConformanceTestsBase<SqlServerRetryingStrategyFixture>(fixture);

[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerStrategyOwnedTransactionTests(SqlServerJobsCoordinationFixture fixture)
    : JobsStrategyOwnedTransactionTests<SqlServerJobsCoordinationFixture>(fixture);
