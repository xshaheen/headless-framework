// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the occupied-instant accounting matrix against SQL Server, on both claim strategies.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerOccupiedInstantTests(SqlServerJobsCoordinationFixture fixture)
    : JobsOccupiedInstantConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
