// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow instance conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerWorkflowInstanceConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerWorkflowInstanceConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override bool SupportsNonBlockingSnapshotReads => false;
}
