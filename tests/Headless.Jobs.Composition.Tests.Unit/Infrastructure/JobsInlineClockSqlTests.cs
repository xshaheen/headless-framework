// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Infrastructure;

/// <summary>
/// The backoff and workflow-deadline gates compare <c>datetimeoffset</c> columns with the statement's own clock.
/// SQL Server has two such clocks, and <c>GETUTCDATE()</c> rounds to 3.33 ms, so a gate read through it can open or
/// close before the instant the store wrote.
/// </summary>
public sealed class JobsInlineClockSqlTests : TestBase
{
    [Fact]
    public void sql_server_gates_read_the_full_precision_clock()
    {
        var (backoff, deadline) = _GateSql(SqlServerDialect.Instance, db =>
            db.UseSqlServer("Server=localhost;Database=model_only")
        );

        backoff.Should().Contain("[IncompatibleBackoffUntil] <= CAST(SYSUTCDATETIME() AS datetimeoffset)");
        deadline.Should().Contain("[DeadlineAt] <= CAST(SYSUTCDATETIME() AS datetimeoffset)");
        (backoff + deadline).Should().NotContain("GETUTCDATE");
    }

    [Fact]
    public void postgresql_gates_read_the_database_clock()
    {
        var (backoff, deadline) = _GateSql(PostgreSqlDialect.Instance, db =>
            db.UseNpgsql("Host=localhost;Database=model_only")
        );

        backoff.Should().MatchRegex("incompatible_?backoff_?until\"? <= now\\(\\)");
        deadline.Should().MatchRegex("deadline_?at\"? <= now\\(\\)");
    }

    private static (string Backoff, string Deadline) _GateSql(
        ISqlDialect dialect,
        Action<DbContextOptionsBuilder> configure
    )
    {
        using var provider = new ServiceCollection()
            .AddSingleton(new JobsStorageOptions())
            .AddSingleton(new JobsSqlDialect(dialect))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder<JobsDbContext>().UseApplicationServiceProvider(provider);
        configure(options);
        using var context = new JobsDbContext(options.Options);
        var jobs = context.Set<TimeJobEntity>();

        return (
            jobs.WhereNotIncompatibleBackedOff(storeNow: null).ToQueryString(),
            jobs.WhereWorkflowDeadlineNotExpired(context, storeNow: null).ToQueryString()
        );
    }
}
