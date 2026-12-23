// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retention conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerRetentionTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRetentionConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
