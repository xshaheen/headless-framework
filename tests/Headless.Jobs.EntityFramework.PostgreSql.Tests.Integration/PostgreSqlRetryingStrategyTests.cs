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
public sealed class PostgreSqlRetryingStrategyFixture
    : PostgreSqlJobsCoordinationFixture,
        ICollectionFixture<PostgreSqlRetryingStrategyFixture>
{
    public override void ConfigureStore(DbContextOptionsBuilder db) => ConfigureRetryingStore(db);
}

[Collection<PostgreSqlRetryingStrategyFixture>]
public sealed class PostgreSqlRetryingClaimRetryConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlClaimRetryConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlStrategyOwnedTransactionTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsStrategyOwnedTransactionTests<PostgreSqlJobsCoordinationFixture>(fixture);
