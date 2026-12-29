// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Infrastructure;

public sealed class JobsLeaseSqlTests : TestBase
{
    [Fact]
    public void postgresql_writes_a_microsecond_change_marker_and_returns_rows() =>
        _AssertLeaseSql(
            PostgreSqlDialect.Instance,
            db => db.UseNpgsql("Host=localhost;Database=model_only"),
            "clock_timestamp()",
            "INTERVAL '1 microsecond'",
            usesReturning: true
        );

    [Fact]
    public void sql_server_writes_a_datetimeoffset_change_marker_and_uses_output() =>
        _AssertLeaseSql(
            SqlServerDialect.Instance,
            db => db.UseSqlServer("Server=localhost;Database=model_only"),
            "SYSUTCDATETIME()",
            "DATEADD(nanosecond, 100,",
            usesReturning: false
        );

    [Fact]
    public void sqlite_writes_a_text_change_marker_and_returns_rows() =>
        _AssertLeaseSql(
            SqliteDialect.Instance,
            db => db.UseSqlite("Data Source=:memory:"),
            "strftime(",
            "rtrim(rtrim(max(strftime('%Y-%m-%d %H:%M:%f', 'now'), strftime('%Y-%m-%d %H:%M:%f', \"ChangedAt\", '+0.001 seconds')), '0'), '.')",
            usesReturning: true
        );

    [Fact]
    public void sqlite_model_configures_parenthesized_millisecond_insert_default_on_every_changed_at_column()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(SqliteDialect.Instance))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<JobsDbContext>()
            .UseApplicationServiceProvider(provider)
            .UseSqlite("Data Source=:memory:");
        using var context = new JobsDbContext(options.Options);

        var changedAtProperties = context
            .Model.GetEntityTypes()
            .Select(entity => entity.FindProperty(nameof(BaseJobEntity.ChangedAt)))
            .Where(static prop => prop is not null)
            .ToArray();

        changedAtProperties.Should().HaveCount(4);
        foreach (var property in changedAtProperties)
        {
            property!
                .GetDefaultValueSql()
                .Should()
                .Be("(rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', 'now'), '0'), '.'))");
        }

        var nextMarkerQuery = context
            .Set<TimeJobEntity>()
            .Select(job => JobsChangeMarker.Next(job.ChangedAt))
            .ToQueryString();
        nextMarkerQuery
            .Should()
            .Contain(
                "rtrim(rtrim(max(strftime('%Y-%m-%d %H:%M:%f', 'now'), strftime('%Y-%m-%d %H:%M:%f', \"t\".\"ChangedAt\", '+0.001 seconds')), '0'), '.')"
            );
    }

    [Fact]
    public void other_store_keeps_current_timestamp_default_and_translation_when_sqlite_converter_is_not_applied()
    {
        var options = new DbContextOptionsBuilder<UnfinalizedOtherStoreDbContext>().UseSqlite("Data Source=:memory:");
        using var context = new UnfinalizedOtherStoreDbContext(options.Options);

        var changedAtProperty = context
            .Model.FindEntityType(typeof(TimeJobEntity))!
            .FindProperty(nameof(BaseJobEntity.ChangedAt))!;
        changedAtProperty.GetDefaultValueSql().Should().Be("CURRENT_TIMESTAMP");

        var nextMarkerQuery = context
            .Set<TimeJobEntity>()
            .Select(job => JobsChangeMarker.Next(job.ChangedAt))
            .ToQueryString();
        nextMarkerQuery.Should().Contain("CURRENT_TIMESTAMP");
    }

    private sealed class UnfinalizedOtherStoreDbContext(DbContextOptions<UnfinalizedOtherStoreDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(
                new TimeJobConfigurations<TimeJobEntity>(
                    Headless.Hosting.HeadlessStorageDefaults.Schema,
                    Headless.Hosting.StorageNamingStyle.PascalCase
                )
            );
        }
    }

    [Fact]
    public void unsupported_provider_fails_before_resolving_a_dialect()
    {
        using var context = Substitute.For<DbContext>();
        var database = Substitute.For<DatabaseFacade>(context);
        database.ProviderName.Returns("Other.Provider");
        context.Database.Returns(database);

        var resolve = () => JobsSqlDialects.Resolve(context);

        resolve.Should().Throw<NotSupportedException>().WithMessage("*Other.Provider*");
    }

    [Fact]
    public void sql_server_database_now_sql_splits_large_offsets_into_int_safe_dateadd_units()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(SqlServerDialect.Instance))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<JobsDbContext>()
            .UseApplicationServiceProvider(provider)
            .UseSqlServer("Server=localhost;Database=model_only");
        using var context = new JobsDbContext(options.Options);
        var rowSet = JobsRowSet.For<TimeJobEntity>(context);

        var zero = rowSet.DatabaseNowSql(nameof(TimeJobEntity.ScheduledAt), TimeSpan.Zero);
        var largePositive = rowSet.DatabaseNowSql(nameof(TimeJobEntity.ScheduledAt), TimeSpan.FromDays(30_000));
        var mixedPositive = rowSet.DatabaseNowSql(
            nameof(TimeJobEntity.ScheduledAt),
            TimeSpan.FromDays(30_000) + TimeSpan.FromSeconds(45) + TimeSpan.FromMilliseconds(250)
        );
        var mixedNegative = rowSet.DatabaseNowSql(
            nameof(TimeJobEntity.ScheduledAt),
            -(TimeSpan.FromDays(30_000) + TimeSpan.FromSeconds(45) + TimeSpan.FromMilliseconds(250))
        );

        zero.Should().Be("TODATETIMEOFFSET(SYSUTCDATETIME(), 0)");
        largePositive.Should().Be("TODATETIMEOFFSET(DATEADD(day, 30000, SYSUTCDATETIME()), 0)");
        mixedPositive
            .Should()
            .Be(
                "TODATETIMEOFFSET(DATEADD(millisecond, 250, DATEADD(second, 45, DATEADD(day, 30000, SYSUTCDATETIME()))), 0)"
            );
        mixedNegative
            .Should()
            .Be(
                "TODATETIMEOFFSET(DATEADD(millisecond, -250, DATEADD(second, -45, DATEADD(day, -30000, SYSUTCDATETIME()))), 0)"
            );
    }

    private static void _AssertLeaseSql(
        ISqlDialect dialect,
        Action<DbContextOptionsBuilder> configure,
        string clock,
        string marker,
        bool usesReturning
    )
    {
        using var provider = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(dialect))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<JobsDbContext>().UseApplicationServiceProvider(provider);
        configure(options);
        using var context = new JobsDbContext(options.Options);

        var predicate = context.Set<TimeJobEntity>().WhereLeaseLive(job => job.Lease).ToQueryString();
        var write = JobsRowSet.For<TimeJobEntity>(context).ToWrite();

        predicate.Should().Contain(clock);
        write.Set.Should().Contain(marker);
        JobsSqlDialects.UsesReturning(context).Should().Be(usesReturning);
    }
}
