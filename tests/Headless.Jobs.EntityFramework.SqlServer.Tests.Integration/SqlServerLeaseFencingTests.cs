// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the lease fencing conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerLeaseFencingTests(SqlServerJobsCoordinationFixture fixture)
    : JobsLeaseFencingConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
