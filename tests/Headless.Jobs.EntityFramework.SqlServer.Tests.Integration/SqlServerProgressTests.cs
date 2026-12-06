// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the stored job progress conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerProgressTests(SqlServerJobsCoordinationFixture fixture)
    : JobsProgressConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
