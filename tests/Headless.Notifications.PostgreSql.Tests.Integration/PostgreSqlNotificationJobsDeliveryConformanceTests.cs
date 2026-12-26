// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<PostgreSqlNotificationLedgerFixture>]
public sealed class PostgreSqlNotificationJobsDeliveryConformanceTests(PostgreSqlNotificationLedgerFixture fixture)
    : NotificationJobsDeliveryConformanceTests<PostgreSqlNotificationLedgerFixture>(fixture)
{
    protected override void ConfigureContext(DbContextOptionsBuilder options) =>
        options.UseNpgsql(Fixture.PooledConnectionString);

    protected override void ConfigureJobsStore(
        JobsOptionsBuilder<TimeJobEntity, CronJobEntity> jobs,
        Action<CoordinationOptions> configureCoordination
    ) =>
        jobs.UsePostgreSql<NotificationJobsDbContext>(coordination =>
            coordination.ConfigureOptions(configureCoordination)
        );
}
