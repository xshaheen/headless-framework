// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<SqlServerNotificationLedgerFixture>]
public sealed class SqlServerNotificationJobsDeliveryConformanceTests(SqlServerNotificationLedgerFixture fixture)
    : NotificationJobsDeliveryConformanceTests<SqlServerNotificationLedgerFixture>(fixture)
{
    protected override void ConfigureContext(DbContextOptionsBuilder options) =>
        options.UseSqlServer(Fixture.PooledConnectionString);

    protected override void ConfigureJobsStore(
        JobsOptionsBuilder<TimeJobEntity, CronJobEntity> jobs,
        Action<CoordinationOptions> configureCoordination
    ) =>
        jobs.UseSqlServer<NotificationJobsDbContext>(coordination =>
            coordination.ConfigureOptions(configureCoordination)
        );
}
