// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Infrastructure;

public sealed class JobsEntityTableTests : TestBase
{
    [Fact]
    public void should_resolve_names_once_per_model_when_contexts_share_it()
    {
        using var provider = _Services("jobs_a");
        using var first = _Context(provider);
        using var second = _Context(provider);

        var table = JobsEntityTable.For<TimeJobEntity>(first);

        JobsEntityTable.For<TimeJobEntity>(second).Should().BeSameAs(table);
        TimeJobRelationalMapping
            .Create<JobsDbContext, TimeJobEntity>(second)
            .Should()
            .BeSameAs(TimeJobRelationalMapping.Create<JobsDbContext, TimeJobEntity>(first));
    }

    [Fact]
    public void should_keep_each_models_own_names_when_schemas_differ()
    {
        using var context = new PlainContext("schema_a");
        using var other = new RenamedContext("schema_b");

        var table = JobsEntityTable.For<PlainRow>(context);
        var renamed = JobsEntityTable.For<PlainRow>(other);

        table.Name.Should().Be("schema_a.plain_rows");
        table.Column(nameof(PlainRow.Name)).Should().Be("\"Name\"");
        renamed.Name.Should().Be("schema_b.renamed_rows");
        renamed.Column(nameof(PlainRow.Name)).Should().Be("row_name");
    }

    [Fact]
    public void should_name_only_indexes_the_model_has()
    {
        using var context = new PlainContext("schema_a");

        var table = JobsEntityTable.For<PlainRow>(context);

        table.KeyIndex.Should().Be("pk_plain");
        table.Index(nameof(PlainRow.Name)).Should().Be("ix_name");
        table.Index(nameof(PlainRow.Rank)).Should().BeNull();
        table.Index("Unmapped").Should().BeNull();
        table.CompositeIndex([nameof(PlainRow.Rank), nameof(PlainRow.Id)]).Should().Be("ix_rank");
        table.CompositeIndex([nameof(PlainRow.Rank), nameof(PlainRow.Id)], "rank > 0").Should().Be("ix_rank");
        table.CompositeIndex([nameof(PlainRow.Rank), nameof(PlainRow.Id)], "rank > 1").Should().BeNull();
        table.CompositeIndex([nameof(PlainRow.Id), nameof(PlainRow.Rank)]).Should().BeNull();
    }

    [Fact]
    public void should_report_a_missing_entity_or_property_by_name()
    {
        using var context = new PlainContext("schema_a");
        var table = JobsEntityTable.For<PlainRow>(context);

        var entity = () => JobsEntityTable.For<TimeJobEntity>(context);
        var property = () => table.Column("Missing");
        var lease = () => table.LeaseProperty(nameof(RowLeaseSnapshot.Holder));

        JobsEntityTable.TryFor<TimeJobEntity>(context).Should().BeNull();
        table.Has("Missing").Should().BeFalse();
        entity.Should().Throw<InvalidOperationException>().WithMessage("*TimeJobEntity*");
        property.Should().Throw<InvalidOperationException>().WithMessage("*PlainRow.Missing*");
        lease.Should().Throw<InvalidOperationException>().WithMessage("*PlainRow.Lease.Holder*");
    }

    [Fact]
    public void should_resolve_every_workflow_mapping_from_the_jobs_model()
    {
        using var provider = _Services("jobs_a");
        using var context = _Context(provider);

        WorkflowInstanceRelationalMapping
            .TryCreate(context)
            .Should()
            .BeSameAs(WorkflowInstanceRelationalMapping.Create(context));
        WorkflowInstanceRelationalMapping.Create(context).DeadlineAtIndex.Should().NotBeNull();
        JobCompensationDescriptorRelationalMapping.Create(context).WorkflowIdStepOrdinalIndex.Should().NotBeNull();
        JobSignalKeyRelationalMapping.Create(context).WorkflowIdIndex.Should().NotBeNull();
        JobSignalQuotaBucketRelationalMapping.TryCreate(context).Should().NotBeNull();
        TimeJobRelationalMapping.Create<JobsDbContext, TimeJobEntity>(context).ClaimableIndex.Should().NotBeNull();
        CronOccurrenceRelationalMapping
            .Create<JobsDbContext, CronJobEntity>(context)
            .Lease.Should()
            .Be(JobsLeaseColumns.For(JobsEntityTable.For<CronJobOccurrenceEntity<CronJobEntity>>(context)));
        CronDefinitionRelationalMapping
            .Create<JobsDbContext, CronJobEntity>(context)
            .Table.Should()
            .Be(JobsEntityTable.For<CronJobEntity>(context).Name);
    }

    private static ServiceProvider _Services(string schema)
    {
        return new ServiceCollection()
            .AddSingleton(new JobsStorageOptions { Schema = schema })
            .AddSingleton(new JobsSqlDialect(PostgreSqlDialect.Instance))
            .BuildServiceProvider();
    }

    private static JobsDbContext _Context(ServiceProvider provider)
    {
        return new JobsDbContext(
            new DbContextOptionsBuilder<JobsDbContext>()
                .UseApplicationServiceProvider(provider)
                .UseNpgsql("Host=localhost;Database=model_only")
                .Options
        );
    }

    private sealed class PlainRow
    {
        public Guid Id { get; init; }

        public string? Name { get; init; }

        public int Rank { get; init; }
    }

    private class PlainContext(string schema) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseNpgsql("Host=localhost;Database=model_only");
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema(schema);
            modelBuilder.Entity<PlainRow>(row =>
            {
                row.ToTable("plain_rows");
                row.HasKey(x => x.Id).HasName("pk_plain");
                row.HasIndex(x => x.Name).HasDatabaseName("ix_name");
                row.HasIndex(x => new { x.Rank, x.Id }).HasFilter("rank > 0").HasDatabaseName("ix_rank");
            });
        }
    }

    private sealed class RenamedContext(string schema) : PlainContext(schema)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<PlainRow>().ToTable("renamed_rows").Property(x => x.Name).HasColumnName("row_name");
        }
    }
}
