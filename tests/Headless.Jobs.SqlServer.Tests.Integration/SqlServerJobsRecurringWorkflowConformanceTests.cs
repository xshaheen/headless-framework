// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the recurring workflow conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerJobsRecurringWorkflowConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRecurringWorkflowConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
