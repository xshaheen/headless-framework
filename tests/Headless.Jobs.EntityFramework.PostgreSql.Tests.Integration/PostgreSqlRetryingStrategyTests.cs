// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>
/// The default fixture with the store's retrying execution strategy enabled. EF refuses a transaction begun outside a
/// retrying strategy, so every Jobs store write that opens one must run inside it; rerunning the conformance suites on
/// this fixture proves each write still behaves the same when it does.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class PostgreSqlRetryingStrategyFixture
    : PostgreSqlJobsCoordinationFixture,
        ICollectionFixture<PostgreSqlRetryingStrategyFixture>
{
    public override void ConfigureStore(DbContextOptionsBuilder db) => ConfigureRetryingStore(db);
}

/// <summary>The claim, lease, and recovery suites on the retrying fixture, on a database of their own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlRetryingClaimsCollection : ICollectionFixture<PostgreSqlRetryingStrategyFixture>;

/// <summary>
/// The recovery, requeue, clock, and schedule-position suites on the retrying fixture, on a database of their own.
/// </summary>
[CollectionDefinition]
public sealed class PostgreSqlRetryingRecoveryCollection : ICollectionFixture<PostgreSqlRetryingStrategyFixture>;

[Collection<PostgreSqlRetryingStrategyFixture>]
public sealed class PostgreSqlRetryingConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingClaimsCollection>]
public sealed class PostgreSqlRetryingClaimConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlClaimConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingStrategyFixture>]
public sealed class PostgreSqlRetryingChainConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlChainConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingClaimsCollection>]
public sealed class PostgreSqlRetryingClaimRetryConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlClaimRetryConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingRecoveryCollection>]
public sealed class PostgreSqlRetryingDatabaseClockConformanceTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlDatabaseClockConformanceTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingRecoveryCollection>]
public sealed class PostgreSqlRetryingRecoveryTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlRecoveryTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingRecoveryCollection>]
public sealed class PostgreSqlRetryingRequeueTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlRequeueTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingClaimsCollection>]
public sealed class PostgreSqlRetryingGenericCronClaimTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlGenericCronClaimTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);

[Collection<PostgreSqlRetryingRecoveryCollection>]
public sealed class PostgreSqlRetryingSchedulePositionTests(PostgreSqlRetryingStrategyFixture fixture)
    : PostgreSqlSchedulePositionTestsBase<PostgreSqlRetryingStrategyFixture>(fixture);
