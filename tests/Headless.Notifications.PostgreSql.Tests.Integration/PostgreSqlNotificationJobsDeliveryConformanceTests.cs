// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;

namespace Tests;

[Collection<PostgreSqlNotificationLedgerFixture>]
public sealed class PostgreSqlNotificationJobsDeliveryConformanceTests(PostgreSqlNotificationLedgerFixture fixture)
    : NotificationJobsDeliveryConformanceTests<PostgreSqlNotificationLedgerFixture>(fixture)
{
    protected override void ConfigureCoordination(HeadlessCoordinationSetupBuilder coordination) =>
        coordination.UsePostgreSql(Fixture.PooledConnectionString);

    protected override void ConfigureJobsStore(JobsOptionsBuilder jobs) =>
        jobs.UsePostgreSql(Fixture.PooledConnectionString);
}
