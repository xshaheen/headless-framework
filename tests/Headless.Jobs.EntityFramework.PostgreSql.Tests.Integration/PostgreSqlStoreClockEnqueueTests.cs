// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the run-now and delayed store-clock enqueue conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlStoreClockEnqueueTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlStoreClockEnqueueTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite.</summary>
public abstract class PostgreSqlStoreClockEnqueueTestsBase<TFixture>(TFixture fixture)
    : JobsStoreClockEnqueueConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture;
