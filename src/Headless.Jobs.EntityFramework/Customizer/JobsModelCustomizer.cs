// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Headless.Jobs;

internal sealed class JobsModelCustomizer(ModelCustomizerDependencies dependencies)
    : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder builder, DbContext context)
    {
        var contractCollation = JobsContractCollation.TryResolve(context.Database.ProviderName);
        // Read from the same option the dedicated JobsDbContext reads. This path previously took the mapping
        // defaults, so a consumer-hosted context put every Jobs table in the default schema whatever the override
        // said.
        var schema = context.GetService<JobsStorageOptions>().Schema;
        // The provider decides the casing: PostgreSQL gets snake_case objects, every other database PascalCase.
        var style = JobsStorageNaming.StyleOf(context);

        var providerName = context.Database.ProviderName;
        builder.ApplyConfiguration(new TimeJobConfigurations(schema, style, contractCollation, providerName));
        builder.ApplyConfiguration(new CronJobConfigurations(schema, style, contractCollation));
        builder.ApplyConfiguration(new CronJobOccurrenceConfigurations(schema, style, contractCollation));
        JobsIdempotencyModelConfiguration.Configure(builder, schema, style, contractCollation);
        WorkflowInstanceConfigurations.Configure(builder, schema, style, contractCollation, providerName);
        JobValueConfigurations.Configure(builder, schema, style, contractCollation);
        JobSignalKeyConfigurations.Configure(builder, schema, style, contractCollation, providerName);
        JobCompensationDescriptorConfigurations.Configure(builder, schema, style, contractCollation, providerName);
        JobWorkflowEventConfigurations.Configure(builder, schema, style, contractCollation, providerName);

        base.Customize(builder, context);
        // Consumer OnModelCreating may rename any column. Build owned SQL only after those mappings have settled.
        JobsKeyedModelConfiguration.Configure(builder, context);
        JobsOccurrenceModelConfiguration.Configure(builder, typeof(CronJobOccurrenceEntity), context);
        JobsAttemptModelConfiguration.Configure(
            builder,
            typeof(TimeJobEntity),
            typeof(CronJobOccurrenceEntity),
            schema,
            style
        );
        JobsLeaseModelConfiguration.Configure(builder, typeof(TimeJobEntity), typeof(CronJobOccurrenceEntity), context);
        JobsInstantModelConfiguration.Configure(builder, context);
    }
}
