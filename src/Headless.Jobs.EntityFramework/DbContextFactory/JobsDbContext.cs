// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Headless.Jobs;

public class JobsDbContext<TTimeJob, TCronJob> : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    public JobsDbContext(DbContextOptions<JobsDbContext<TTimeJob, TCronJob>> options)
        : base(options) { }

    protected JobsDbContext(DbContextOptions options)
        : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var schema = this.GetService<JobsStorageOptions>().Schema;

        var contractCollation = JobsContractCollation.TryResolve(Database.ProviderName);
        var style = JobsStorageNaming.StyleOf(this);

        var providerName = Database.ProviderName;
        modelBuilder.ApplyConfiguration(
            new TimeJobConfigurations<TTimeJob>(schema, style, contractCollation, providerName)
        );
        modelBuilder.ApplyConfiguration(new CronJobConfigurations<TCronJob>(schema, style, contractCollation));
        modelBuilder.ApplyConfiguration(
            new CronJobOccurrenceConfigurations<TCronJob>(schema, style, contractCollation)
        );
        JobsIdempotencyModelConfiguration.Configure(modelBuilder, schema, style, contractCollation);
        WorkflowInstanceConfigurations.Configure(modelBuilder, schema, style, contractCollation, providerName);
        JobValueConfigurations.Configure(modelBuilder, schema, style, contractCollation);
        JobSignalKeyConfigurations.Configure(modelBuilder, schema, style, contractCollation, providerName);
        JobCompensationDescriptorConfigurations.Configure(modelBuilder, schema, style, contractCollation, providerName);
        JobWorkflowEventConfigurations.Configure(modelBuilder, schema, style, contractCollation, providerName);
        base.OnModelCreating(modelBuilder);
        JobsKeyedModelConfiguration.Configure<TTimeJob>(modelBuilder, this);
        JobsOccurrenceModelConfiguration.Configure(modelBuilder, typeof(CronJobOccurrenceEntity<TCronJob>), this);
        JobsAttemptModelConfiguration.Configure(
            modelBuilder,
            typeof(TTimeJob),
            typeof(CronJobOccurrenceEntity<TCronJob>),
            schema,
            style
        );
        JobsLeaseModelConfiguration.Configure(
            modelBuilder,
            typeof(TTimeJob),
            typeof(CronJobOccurrenceEntity<TCronJob>),
            this
        );
        JobsInstantModelConfiguration.Configure(modelBuilder, this);
    }
}

public class JobsDbContext(DbContextOptions<JobsDbContext> options)
    : JobsDbContext<TimeJobEntity, CronJobEntity>(options);
