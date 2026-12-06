// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the typed-chain runtime conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlChainConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlChainConformanceTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlChainConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsChainConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture;
