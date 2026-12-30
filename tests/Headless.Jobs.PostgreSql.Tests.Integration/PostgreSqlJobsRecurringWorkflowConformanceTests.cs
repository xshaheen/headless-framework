// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the recurring workflow conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlJobsRecurringWorkflowConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRecurringWorkflowConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
