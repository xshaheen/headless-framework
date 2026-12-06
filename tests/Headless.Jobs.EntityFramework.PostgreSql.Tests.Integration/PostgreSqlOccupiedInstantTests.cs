// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the occupied-instant accounting matrix against PostgreSQL, on both claim strategies.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlOccupiedInstantTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsOccupiedInstantConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
