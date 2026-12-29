// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the typed-chain runtime conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerChainConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerChainConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run with READ_COMMITTED_SNAPSHOT off and on.</summary>
public abstract class SqlServerChainConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsServerChainConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
