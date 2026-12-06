// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the misfire-recovery conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlRecoveryTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlRecoveryTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlRecoveryTestsBase<TFixture>(TFixture fixture)
    : JobsRecoveryConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture;
