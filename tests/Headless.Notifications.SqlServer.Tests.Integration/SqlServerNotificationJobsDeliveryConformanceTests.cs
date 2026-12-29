// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;

namespace Tests;

[Collection<SqlServerNotificationLedgerFixture>]
public sealed class SqlServerNotificationJobsDeliveryConformanceTests(SqlServerNotificationLedgerFixture fixture)
    : NotificationJobsDeliveryConformanceTests<SqlServerNotificationLedgerFixture>(fixture)
{
    protected override void ConfigureCoordination(HeadlessCoordinationSetupBuilder coordination) =>
        coordination.UseSqlServer(Fixture.PooledConnectionString);

    protected override void ConfigureJobsStore(JobsOptionsBuilder jobs) =>
        jobs.UseSqlServer(Fixture.PooledConnectionString);
}
