// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Infrastructure;

/// <summary>
/// The model-customizer path is the one a consumer-hosted DbContext takes. It used to apply the Jobs configurations
/// with their mapping defaults and map the reservation table to a constant schema, so a configured override reached
/// only the dedicated JobsDbContext. These cover that every table the customizer maps reads the one storage option.
/// </summary>
public sealed class JobsModelCustomizerSchemaTests : TestBase
{
    private const string _CustomSchema = "jobs_custom";

    [Fact]
    public void sql_server_model_uses_the_database_lease_clock_without_native_claim_registration()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<JobsDbContext>()
            .UseSqlServer("Server=localhost;Database=model_only")
            .UseApplicationServiceProvider(provider)
            .Options;
        using var context = new JobsDbContext(options);

        var sql = context.Set<TimeJobEntity>().WhereLeaseLive(job => job.Lease).ToQueryString();

        sql.Should().Contain("TODATETIMEOFFSET(SYSUTCDATETIME(), 0)");
    }

    [Fact]
    public void standalone_model_requires_a_jobs_dialect_even_when_another_store_has_one()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton<Headless.Sql.ISqlDialect>(SqliteDialect.Instance)
            .BuildServiceProvider();
        using var context = _StandaloneContext(services);

        var build = () => context.Model;

        build.Should().Throw<InvalidOperationException>().WithMessage("*JobsSqlDialect*");
    }

    [Fact]
    public void standalone_model_rejects_a_dialect_for_a_different_database()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance))
            .BuildServiceProvider();
        using var context = _StandaloneContext(services);

        var build = () => context.Model;

        build.Should().Throw<InvalidOperationException>().WithMessage("*SQL Server*Sqlite*");
    }

    private static JobsDbContext _StandaloneContext(IServiceProvider services) =>
        new(
            new DbContextOptionsBuilder<JobsDbContext>()
                .UseSqlite("Data Source=:memory:")
                .UseApplicationServiceProvider(services)
                .EnableServiceProviderCaching(false)
                .Options
        );

    [Fact]
    public void customizer_maps_the_reservation_table_into_the_configured_schema()
    {
        using var context = _CreateCustomizedContext(_CustomSchema);

        var reservation = context.Model.FindEntityType(typeof(JobIdempotencyReservationEntity));

        reservation.Should().NotBeNull("the customizer maps the Jobs-owned reservation table");
        reservation!.GetSchema().Should().Be(_CustomSchema);
    }

    [Fact]
    public void customizer_maps_every_jobs_table_into_the_configured_schema()
    {
        using var context = _CreateCustomizedContext(_CustomSchema);

        context.Model.FindEntityType(typeof(TimeJobEntity))!.GetSchema().Should().Be(_CustomSchema);
        context.Model.FindEntityType(typeof(CronJobEntity))!.GetSchema().Should().Be(_CustomSchema);
        context.Model.FindEntityType(typeof(CronJobOccurrenceEntity))!.GetSchema().Should().Be(_CustomSchema);
    }

    [Fact]
    public void customizer_names_the_cron_indexes_after_their_tables()
    {
        // Every Headless feature shares one default schema, where PostgreSQL index names must be unique, so each
        // index name carries the table it belongs to.
        using var context = _CreateCustomizedContext(_CustomSchema);

        context
            .Model.FindEntityType(typeof(CronJobEntity))!
            .GetIndexes()
            .Select(index => index.GetDatabaseName())
            .Should()
            .Contain("IX_CronJobs_Function_Expression");
        context
            .Model.FindEntityType(typeof(CronJobOccurrenceEntity))!
            .GetIndexes()
            .Select(index => index.GetDatabaseName())
            .Should()
            .Contain("UQ_CronJobOccurrences_CronJobId_ScheduledAt");
    }

    [Fact]
    public void customizer_excludes_every_jobs_table_from_audit_capture()
    {
        // An application context that audits by default would otherwise write audit rows for every claim, heartbeat,
        // and sweep. The annotation name is the contract Headless audit capture reads.
        using var context = _CreateCustomizedContext(_CustomSchema);

        foreach (
            var type in new[]
            {
                typeof(TimeJobEntity),
                typeof(CronJobEntity),
                typeof(CronJobOccurrenceEntity),
                typeof(JobIdempotencyReservationEntity),
            }
        )
        {
            var annotation = context.Model.FindEntityType(type)!.FindAnnotation("Headless:AuditLog:EntityIsAudited");

            annotation.Should().NotBeNull("{0} declares its audit policy", type.Name);
            annotation!.Value.Should().Be(false, "{0} is scheduler bookkeeping", type.Name);
        }
    }

    [Fact]
    public void customizer_falls_back_to_the_default_schema_when_nothing_is_configured()
    {
        using var context = _CreateCustomizedContext(HeadlessStorageDefaults.Schema);

        context
            .Model.FindEntityType(typeof(JobIdempotencyReservationEntity))!
            .GetSchema()
            .Should()
            .Be(HeadlessStorageDefaults.Schema);
        context.Model.FindEntityType(typeof(TimeJobEntity))!.GetSchema().Should().Be(HeadlessStorageDefaults.Schema);
    }

    /// <summary>
    /// Builds a consumer-shaped context (a plain DbContext, not a JobsDbContext) whose model is produced by the Jobs
    /// customizer, with the storage option reachable exactly as the real registration leaves it: through the
    /// application service provider the context is bound to.
    /// </summary>
    private static ConsumerDbContext _CreateCustomizedContext(string schema)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new JobsStorageOptions { Schema = schema });
        services.AddSingleton(new JobsSqlDialect(SqliteDialect.Instance));
        var provider = services.BuildServiceProvider();

        var options = new DbContextOptionsBuilder<ConsumerDbContext>()
            .UseSqlite("Data Source=:memory:")
            .ReplaceService<IModelCustomizer, JobsModelCustomizer>()
            .UseApplicationServiceProvider(provider)
            // EF keys its model cache on the context type, so without a private internal provider every case here
            // would assert against whichever schema the first-built model happened to use.
            .EnableServiceProviderCaching(false)
            .Options;

        return new ConsumerDbContext(options);
    }

    [Fact]
    public void standalone_jobs_db_context_maps_the_reservation_table_into_the_configured_schema()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions { Schema = _CustomSchema })
            .AddSingleton(new JobsSqlDialect(SqliteDialect.Instance))
            .BuildServiceProvider();
        using var context = _StandaloneContext(services);

        var reservation = context.Model.FindEntityType(typeof(JobIdempotencyReservationEntity));

        reservation.Should().NotBeNull("standalone JobsDbContext must map every Jobs table including reservations");
        reservation!.GetSchema().Should().Be(_CustomSchema);
        var auditAnnotation = reservation.FindAnnotation("Headless:AuditLog:EntityIsAudited");
        auditAnnotation.Should().NotBeNull();
        auditAnnotation!.Value.Should().Be(false);
    }

    [Fact]
    public void finalize_jobs_model_backfills_ordinal_collation_on_workflow_step_and_result_columns()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions { Schema = _CustomSchema })
            .AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<ManualSqlServerDbContext>()
            .UseSqlServer("Server=localhost;Database=model_only")
            .UseApplicationServiceProvider(services)
            .EnableServiceProviderCaching(false)
            .Options;
        using var context = new ManualSqlServerDbContext(options);

        var model = context.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(TimeJobEntity))!;

        foreach (
            var propertyName in new[]
            {
                nameof(TimeJobEntity.StepName),
                nameof(TimeJobEntity.ResultName),
                nameof(TimeJobEntity.ResultVersion),
                nameof(TimeJobEntity.DecisionPath),
                nameof(TimeJobEntity.SelectedDecisionPath),
                nameof(TimeJobEntity.SignalName),
                nameof(TimeJobEntity.SignalVersion),
                nameof(TimeJobEntity.SignalOccurrence),
            }
        )
        {
            entity
                .FindProperty(propertyName)!
                .GetCollation()
                .Should()
                .Be("Latin1_General_100_BIN2", "{0} must use ordinal collation on SQL Server", propertyName);
        }
    }

    [Fact]
    public void finalize_jobs_model_skips_cron_occurrence_configuration_when_only_time_jobs_are_mapped()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions { Schema = _CustomSchema })
            .AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<TimeJobOnlySqlServerDbContext>()
            .UseSqlServer("Server=localhost;Database=model_only")
            .UseApplicationServiceProvider(services)
            .EnableServiceProviderCaching(false)
            .Options;
        using var context = new TimeJobOnlySqlServerDbContext(options);

        var model = context.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;

        model.FindEntityType(typeof(TimeJobEntity)).Should().NotBeNull();
        model.FindEntityType(typeof(TimeJobAttemptEntity)).Should().NotBeNull();
        model.FindEntityType(typeof(CronJobOccurrenceEntity)).Should().BeNull();
        model.FindEntityType(typeof(CronJobOccurrenceAttemptEntity)).Should().BeNull();
    }

    private sealed class ConsumerDbContext(DbContextOptions<ConsumerDbContext> options) : DbContext(options);

    private sealed class ManualSqlServerDbContext(DbContextOptions<ManualSqlServerDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(new TimeJobConfigurations(_CustomSchema, StorageNamingStyle.PascalCase));
            modelBuilder.ApplyConfiguration(new CronJobConfigurations(_CustomSchema, StorageNamingStyle.PascalCase));
            modelBuilder.ApplyConfiguration(
                new CronJobOccurrenceConfigurations(_CustomSchema, StorageNamingStyle.PascalCase)
            );
            modelBuilder.FinalizeJobsModel(this);
        }
    }

    private sealed class TimeJobOnlySqlServerDbContext(DbContextOptions<TimeJobOnlySqlServerDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(new TimeJobConfigurations(_CustomSchema, StorageNamingStyle.PascalCase));
            modelBuilder.FinalizeJobsModel(this);
        }
    }
}
