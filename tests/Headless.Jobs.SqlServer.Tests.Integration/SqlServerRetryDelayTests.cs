// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retry delay conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRetryDelayTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRetryDelayConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
