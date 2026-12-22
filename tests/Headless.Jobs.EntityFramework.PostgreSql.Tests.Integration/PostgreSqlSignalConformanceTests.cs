// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlSignalConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
