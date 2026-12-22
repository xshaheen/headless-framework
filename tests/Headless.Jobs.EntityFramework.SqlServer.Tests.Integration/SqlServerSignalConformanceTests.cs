// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerSignalConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
