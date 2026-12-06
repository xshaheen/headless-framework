// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failed-job requeue conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRequeueTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerRequeueTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerRequeueTestsBase<TFixture>(TFixture fixture)
    : JobsRequeueConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
