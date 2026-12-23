// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Tests.RowLocks;

namespace Tests;

public sealed class PostgreSqlRowLockSqlTests : RowLockSqlTests
{
    protected override string UpdateLockSql => "FOR UPDATE OF l";

    protected override void Configure(DbContextOptionsBuilder<RowLockDbContext> builder, bool enableRowLocks)
    {
        builder.UseNpgsql("Host=unreachable.invalid");

        if (enableRowLocks)
        {
            builder.UsePostgreSqlRowLocks();
        }
    }

    protected override void SplitQueries(DbContextOptionsBuilder<RowLockDbContext> builder)
    {
        builder.UseNpgsql(x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    }

    [Theory]
    [InlineData(RowLockWait.Wait, "")]
    [InlineData(RowLockWait.SkipLocked, " SKIP LOCKED")]
    [InlineData(RowLockWait.NoWait, " NOWAIT")]
    public void should_end_the_query_with_the_locking_clause(RowLockWait wait, string suffix)
    {
        Sql(db => db.Orders.ForUpdate(wait)).Should().EndWith($"\nFOR UPDATE OF l{suffix}");
        Sql(db => db.Orders.ForNoKeyUpdate(wait)).Should().EndWith($"\nFOR NO KEY UPDATE OF l{suffix}");
        Sql(db => db.Orders.ForShare(wait)).Should().EndWith($"\nFOR SHARE OF l{suffix}");
    }

    [Fact]
    public void should_wait_by_default()
    {
        Sql(db => db.Orders.ForNoKeyUpdate()).Should().EndWith("\nFOR NO KEY UPDATE OF l");
    }

    [Fact]
    public void should_lock_inside_the_subquery_that_pages_the_locked_table()
    {
        var sql = Sql(db => db.Orders.OrderBy(x => x.Code).Include(x => x.Lines).ForUpdate().Take(2));

        sql.Should().MatchRegex(@"LIMIT @?\w+\s+FOR UPDATE OF l\s+\) AS");
        sql.Split("FOR UPDATE").Should().HaveCount(2);
    }
}
