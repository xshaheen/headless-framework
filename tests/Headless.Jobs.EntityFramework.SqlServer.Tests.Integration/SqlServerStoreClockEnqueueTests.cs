// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the run-now and delayed store-clock enqueue conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerStoreClockEnqueueTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerStoreClockEnqueueTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite.</summary>
public abstract class SqlServerStoreClockEnqueueTestsBase<TFixture>(TFixture fixture)
    : JobsStoreClockEnqueueConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
