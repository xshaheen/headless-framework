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
            "rtrim(rtrim(strftime(",
            usesReturning: true
        );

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
