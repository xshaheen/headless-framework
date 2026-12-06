// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the typed-chain runtime conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerChainConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerChainConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerChainConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsChainConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
