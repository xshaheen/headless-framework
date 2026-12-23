// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Tests.RowLocks;

namespace Tests;

public sealed class SqlServerRowLockSqlTests : RowLockSqlTests
{
    protected override string UpdateLockSql => "WITH (UPDLOCK, ROWLOCK, INDEX(1))";

    protected override void Configure(DbContextOptionsBuilder<RowLockDbContext> builder, bool enableRowLocks)
    {
        builder.UseSqlServer("Server=unreachable.invalid");

        if (enableRowLocks)
        {
            builder.UseSqlServerRowLocks();
        }
    }

    protected override void SplitQueries(DbContextOptionsBuilder<RowLockDbContext> builder)
    {
        builder.UseSqlServer(x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    }

    [Theory]
    [InlineData(RowLockWait.Wait, "", "")]
    [InlineData(RowLockWait.SkipLocked, ", REPEATABLEREAD, READPAST", ", READPAST")]
    [InlineData(RowLockWait.NoWait, ", NOWAIT", ", NOWAIT")]
    public void should_hint_only_the_locked_table(RowLockWait wait, string updateSuffix, string shareSuffix)
    {
        Sql(db => db.Orders.Include(x => x.Lines).ForUpdate(wait))
            .Should()
            .Contain($"FROM [LockOrders] AS [l] WITH (UPDLOCK, ROWLOCK{updateSuffix})")
            .And.Contain("[LockCustomers] AS [l0] ON")
            .And.Contain("[LockOrderLines] AS [l1] ON");

        Sql(db => db.Orders.ForShare(wait))
            .Should()
            .Contain($"FROM [LockOrders] AS [l] WITH (REPEATABLEREAD, ROWLOCK{shareSuffix})");
    }

    [Fact]
    public void should_hint_the_locked_table_inside_the_subquery_that_pages_it()
    {
        var sql = Sql(db => db.Orders.OrderBy(x => x.Code).Include(x => x.Lines).ForUpdate().Take(2));

        sql.Should().Contain("FROM [LockOrders] AS [l] WITH (UPDLOCK, ROWLOCK)");
        sql.Split("WITH (").Should().HaveCount(3);
    }

    [Fact]
    public void should_refuse_a_no_key_update_lock()
    {
        var query = () => Sql(db => db.Orders.ForNoKeyUpdate());

        query.Should().Throw<InvalidOperationException>().WithMessage("SQL Server has no row lock for ForNoKeyUpdate*");
    }

    [Fact]
    public void should_refuse_a_table_without_a_primary_key()
    {
        var query = () => Sql(db => db.Readings.ForUpdate());

        query.Should().Throw<InvalidOperationException>().WithMessage("*needs a primary key*LockReadings*");
    }
}
