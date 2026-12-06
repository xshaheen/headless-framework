// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the misfire-recovery conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRecoveryTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerRecoveryTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerRecoveryTestsBase<TFixture>(TFixture fixture)
    : JobsRecoveryConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
