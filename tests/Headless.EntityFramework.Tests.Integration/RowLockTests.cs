// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless;
using Headless.EntityFramework;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Tests.RowLocks;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

/// <summary>
/// Proves on each engine which statements of another transaction a row lock stops, which rows it covers, and that the
/// locked query still returns the rows, order, and concurrency column of the unlocked one.
/// </summary>
public abstract class RowLockTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IRowLockFixture
{
    protected TFixture Fixture { get; } = fixture;

    [Fact]
    public async Task should_hold_a_competing_update_until_the_locking_transaction_ends()
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();
        await holder.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);

        var update = updateAsync();
        await WaitUntilBlockedAsync();
        update.IsCompleted.Should().BeFalse();

        await holder.Database.CommitTransactionAsync(AbortToken);

        (await update).Should().Be(1);

        async Task<int> updateAsync()
        {
            await using var other = await BeginAsync();

            return await SetQuantityAsync(other, order.Id, 7);
        }
    }

    [Fact]
    public async Task should_read_the_values_the_previous_holder_committed()
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();
        await SetQuantityAsync(holder, order.Id, 5);

        await using var waiter = await BeginAsync();
        var locking = waiter.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);
        await WaitUntilBlockedAsync();
        await holder.Database.CommitTransactionAsync(AbortToken);

        (await locking).Quantity.Should().Be(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_block_a_competing_update_whatever_the_locked_query_projects(bool share)
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();
        var byCode = holder.Orders.IgnoreQueryFilters().Where(x => x.Code == order.Code);

        // The code index alone answers this query, so an engine that locks only what it reads would miss the row.
        var id = await (share ? byCode.ForShare() : byCode.ForUpdate()).Select(x => x.Id).SingleAsync(AbortToken);

        id.Should().Be(order.Id);
        (await CanUpdateOrderAsync(order.Id)).Should().BeFalse();

        await holder.Database.RollbackTransactionAsync(AbortToken);
        (await CanUpdateOrderAsync(order.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task should_let_readers_share_a_lock_that_blocks_writers()
    {
        var order = await InsertOrderAsync();
        await using var first = await BeginAsync();
        await using var second = await BeginAsync();

        await first.Orders.Where(x => x.Id == order.Id).ForShare().SingleAsync(AbortToken);
        await second.Orders.Where(x => x.Id == order.Id).ForShare(RowLockWait.NoWait).SingleAsync(AbortToken);

        (await CanUpdateOrderAsync(order.Id)).Should().BeFalse();
        (await CanLockForUpdateAsync(order.Id)).Should().Be(Fixture.UpdateLockAdmitsSharedReaders);
    }

    [Fact]
    public async Task should_admit_a_shared_reader_beside_an_update_lock_only_where_the_engine_does()
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();
        await holder.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);

        await using var reader = await BeginAsync();
        var shared = () =>
            reader.Orders.Where(x => x.Id == order.Id).ForShare(RowLockWait.NoWait).SingleAsync(AbortToken);

        if (Fixture.UpdateLockAdmitsSharedReaders)
        {
            (await shared()).Id.Should().Be(order.Id);
        }
        else
        {
            RelationalFaults
                .IsLockNotAvailable((await shared.Should().ThrowAsync<Exception>()).Which)
                .Should()
                .BeTrue();
        }
    }

    [Theory]
    [InlineData(false, IsolationLevel.ReadCommitted)]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    [InlineData(false, IsolationLevel.Serializable)]
    [InlineData(true, IsolationLevel.Serializable)]
    public async Task should_leave_out_locked_rows_when_skipping(bool share, IsolationLevel isolation)
    {
        var customer = await InsertCustomerAsync();
        var locked = await InsertOrderAsync(customer, code: "a");
        var free = await InsertOrderAsync(customer, code: "b");
        await using var holder = await BeginAsync();
        await SetQuantityAsync(holder, locked.Id, 5);

        await using var worker = await BeginAsync(isolation);
        var mine = worker.Orders.Where(x => x.CustomerId == customer.Id).OrderBy(x => x.Code);

        var claimed = await (share ? mine.ForShare(RowLockWait.SkipLocked) : mine.ForUpdate(RowLockWait.SkipLocked))
            .Take(1)
            .Select(x => x.Id)
            .ToListAsync(AbortToken);

        claimed.Should().Equal(free.Id);
        (await CanUpdateOrderAsync(free.Id)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_at_once_on_a_locked_row_when_not_waiting(bool share)
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();
        await SetQuantityAsync(holder, order.Id, 5);

        await using var other = await BeginAsync();
        var query = other.Orders.Where(x => x.Id == order.Id);

        var locking = () =>
            (share ? query.ForShare(RowLockWait.NoWait) : query.ForUpdate(RowLockWait.NoWait)).ToListAsync(AbortToken);

        var failure = await locking.Should().ThrowAsync<Exception>();
        RelationalFaults.IsLockNotAvailable(failure.Which).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_joined_and_included_rows_unlocked()
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();

        // The filter joins the customer, the include joins it again with the lines, and Take adds a subquery.
        var loaded = await holder
            .Orders.Where(x => x.Id == order.Id)
            .OrderBy(x => x.Code)
            .Include(x => x.Customer)
            .Include(x => x.Lines)
            .ForUpdate()
            .Take(1)
            .ToListAsync(AbortToken);

        loaded.Should().ContainSingle().Which.Lines.Should().HaveCount(2);
        (await CanUpdateOrderAsync(order.Id)).Should().BeFalse();

        (
            await SucceedsWithoutWaitingAsync(db =>
                db.Customers.Where(x => x.Id == order.CustomerId)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Visits, 1), AbortToken)
            )
        )
            .Should()
            .BeTrue();

        (
            await SucceedsWithoutWaitingAsync(db =>
                db.Lines.Where(x => x.OrderId == order.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Quantity, 1), AbortToken)
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_leave_rows_joined_after_the_lock_unlocked()
    {
        var order = await InsertOrderAsync();
        await using var holder = await BeginAsync();

        await holder
            .Orders.Where(x => x.Id == order.Id)
            .ForUpdate()
            .Join(holder.Customers, x => x.CustomerId, x => x.Id, (x, y) => new { x.Id, y.Visits })
            .SingleAsync(AbortToken);

        (await CanUpdateOrderAsync(order.Id)).Should().BeFalse();
        (
            await SucceedsWithoutWaitingAsync(db =>
                db.Customers.Where(x => x.Id == order.CustomerId)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Visits, 1), AbortToken)
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_not_lock_other_rows_of_the_same_table()
    {
        var customer = await InsertCustomerAsync();
        var locked = await InsertOrderAsync(customer);
        var other = await InsertOrderAsync(customer);
        await using var holder = await BeginAsync();

        await holder.Orders.Where(x => x.Id == locked.Id).ForUpdate().SingleAsync(AbortToken);

        (await CanUpdateOrderAsync(other.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_the_tenant_filter_and_the_order()
    {
        var customer = await InsertCustomerAsync();
        var second = await InsertOrderAsync(customer, code: "b");
        var first = await InsertOrderAsync(customer, code: "a");
        var foreign = await InsertOrderAsync(customer, code: "c", tenantId: "tenant-b");
        await using var holder = await BeginAsync();

        var ids = await holder
            .Orders.Where(x => x.CustomerId == customer.Id)
            .OrderBy(x => x.Code)
            .ForUpdate()
            .Select(x => x.Id)
            .ToListAsync(AbortToken);

        ids.Should().Equal(first.Id, second.Id);

        // SQL Server can touch a row it later filters out, so only the result is promised, not a free foreign row.
        ids.Should().NotContain(foreign.Id);
    }

    [Theory]
    [InlineData("take")]
    [InlineData("skip and take")]
    [InlineData("take, reorder, take")]
    [InlineData("take and filter")]
    [InlineData("list contains")]
    [InlineData("correlated subquery")]
    [InlineData("same-table subquery")]
    [InlineData("projected collection")]
    [InlineData("flattened collection")]
    [InlineData("left join")]
    [InlineData("tags")]
    public async Task should_lock_the_rows_the_unlocked_query_returns(string shape)
    {
        var customer = await _InsertRankedOrdersAsync();
        await using var plain = Fixture.CreateContext();
        await using var holder = await BeginAsync();

        var expected = await _RunShapeAsync(shape, plain, customer.Id, static x => x);
        var locked = await _RunShapeAsync(shape, holder, customer.Id, static x => x.ForUpdate());

        expected.Should().NotBeEmpty();
        locked.Should().Equal(expected);

        // SQL Server can also lock rows its plan reads and filters out, so only the returned rows are promised.
        foreach (var id in locked.Distinct())
        {
            (await CanUpdateOrderAsync(id)).Should().BeFalse();
        }

        (
            await SucceedsWithoutWaitingAsync(db =>
                db.Lines.Where(x => locked.Contains(x.OrderId))
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Quantity, 1), AbortToken)
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_lock_the_rows_a_skip_passes_over()
    {
        var customer = await _InsertRankedOrdersAsync();
        await using var holder = await BeginAsync();
        var ranked = holder.Orders.Where(x => x.CustomerId == customer.Id).OrderBy(x => x.Code);
        var skipped = await ranked.Select(x => x.Id).FirstAsync(AbortToken);

        var page = await ranked.Skip(2).Take(2).ForUpdate().Select(x => x.Id).ToListAsync(AbortToken);

        page.Should().HaveCount(2).And.NotContain(skipped);
        (await CanUpdateOrderAsync(skipped)).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_the_concurrency_column_of_a_locked_entity()
    {
        var order = await InsertOrderAsync();
        await using var stale = Fixture.CreateContext();
        var staleOrder = await stale.Orders.SingleAsync(x => x.Id == order.Id, AbortToken);

        await using var holder = await BeginAsync();
        var locked = await holder.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);
        locked.Quantity = 9;
        await holder.SaveChangesAsync(AbortToken);
        await holder.Database.CommitTransactionAsync(AbortToken);

        staleOrder.Quantity = 3;
        var save = () => stale.SaveChangesAsync(AbortToken);
        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task should_keep_the_values_of_an_instance_the_context_already_tracks()
    {
        var order = await InsertOrderAsync();
        await using var db = await BeginAsync();
        var tracked = await db.Orders.SingleAsync(x => x.Id == order.Id, AbortToken);
        (await CanUpdateOrderAsync(order.Id, quantity: 42, commit: true)).Should().BeTrue();

        var locked = await db.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);

        locked.Should().BeSameAs(tracked);
        locked.Quantity.Should().Be(0);

        await db.Entry(locked).ReloadAsync(AbortToken);
        locked.Quantity.Should().Be(42);
    }

    [Fact]
    public async Task should_return_nothing_for_a_missing_row()
    {
        await using var db = await BeginAsync();

        var missing = await db.Orders.Where(x => x.Id == Guid.NewGuid()).ForUpdate().FirstOrDefaultAsync(AbortToken);

        missing.Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_to_lock_outside_a_transaction_and_accept_an_ambient_one()
    {
        var order = await InsertOrderAsync();
        await using var db = Fixture.CreateContext();
        var query = () => db.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);

        await query.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs an active transaction*");

        using var scope = new TransactionScope(
            TransactionScopeOption.RequiresNew,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled
        );
        (await query()).Id.Should().Be(order.Id);

        bool canUpdate;

        using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            canUpdate = await CanUpdateOrderAsync(order.Id);
        }

        canUpdate.Should().BeFalse();
    }

    [Fact]
    public async Task should_lock_in_a_transaction_the_connection_was_enlisted_in()
    {
        var order = await InsertOrderAsync();
        await using var db = Fixture.CreateContext();
        await db.Database.OpenConnectionAsync(AbortToken);
        using var transaction = new CommittableTransaction(
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }
        );
        db.Database.EnlistTransaction(transaction);

        await db.Orders.Where(x => x.Id == order.Id).ForUpdate().SingleAsync(AbortToken);

        (await CanUpdateOrderAsync(order.Id)).Should().BeFalse();
    }

    /// <summary>Inserts six orders of one customer, with codes a to f and quantities 1 to 6.</summary>
    private async Task<LockCustomer> _InsertRankedOrdersAsync()
    {
        var customer = await InsertCustomerAsync();
        await using var db = Fixture.CreateContext();

        db.AddRange(
            Enumerable
                .Range(1, 6)
                .Select(rank => new LockOrder
                {
                    CustomerId = customer.Id,
                    Code = ((char)('a' + rank - 1)).ToString(),
                    Quantity = rank,
                    Lines = [new(), new()],
                })
        );
        await db.SaveChangesAsync(AbortToken);

        return customer;
    }

    private static async Task<List<Guid>> _RunShapeAsync(
        string shape,
        RowLockDbContext db,
        Guid customerId,
        Func<IQueryable<LockOrder>, IQueryable<LockOrder>> rowLock
    )
    {
        var orders = db.Orders.Where(x => x.CustomerId == customerId);
        var ranked = orders.OrderBy(x => x.Code);
        string[] codes = ["b", "d"];

        switch (shape)
        {
            case "projected collection":
                var projected = await rowLock(ranked)
                    .Select(x => new { x.Id, Lines = x.Lines.Select(y => y.Id).ToList() })
                    .ToListAsync(AbortToken);
                projected.Should().OnlyContain(x => x.Lines.Count == 2);

                return projected.ConvertAll(x => x.Id);
            case "flattened collection":
                var flattened = await rowLock(orders.Where(x => x.Quantity <= 2))
                    .SelectMany(
                        x => x.Lines.DefaultIfEmpty(),
                        (x, y) =>
                            new
                            {
                                x.Id,
                                x.Code,
                                LineId = (Guid?)y!.Id,
                            }
                    )
                    .OrderBy(x => x.Code)
                    .ToListAsync(AbortToken);
                flattened.Should().HaveCount(4).And.OnlyContain(x => x.LineId != null);

                return flattened.ConvertAll(x => x.Id);
            case "left join":
                var joined = await rowLock(orders.Where(x => x.Quantity <= 2))
                    .LeftJoin(
                        db.Lines,
                        x => x.Id,
                        x => x.OrderId,
                        (x, y) =>
                            new
                            {
                                x.Id,
                                x.Code,
                                LineId = (Guid?)y!.Id,
                            }
                    )
                    .OrderBy(x => x.Code)
                    .ToListAsync(AbortToken);
                joined.Should().HaveCount(4).And.OnlyContain(x => x.LineId != null);

                return joined.ConvertAll(x => x.Id);
        }

        var query = shape switch
        {
            "take" => rowLock(ranked.Take(2)),
            "skip and take" => rowLock(ranked.Skip(2).Take(2)),
            "take, reorder, take" => rowLock(ranked.Take(4)).OrderByDescending(x => x.Code).Take(2),
            "take and filter" => rowLock(ranked.Take(3).Where(x => x.Quantity > 1)),
            "list contains" => rowLock(ranked.Where(x => codes.Contains(x.Code))),
            "correlated subquery" => rowLock(
                ranked.Where(x => db.Lines.Any(y => y.OrderId == x.Id && y.Quantity < x.Quantity - 2))
            ),
            "same-table subquery" => rowLock(
                orders.Where(x => x.Quantity == db.Orders.Where(y => y.CustomerId == customerId).Max(y => y.Quantity))
            ),
            "tags" => rowLock(ranked.TagWith("before")).TagWith("after"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, message: null),
        };

        return (await query.ToListAsync(AbortToken)).ConvertAll(x => x.Id);
    }

    protected async Task<RowLockDbContext> BeginAsync(
        IsolationLevel isolation = IsolationLevel.ReadCommitted,
        bool pooled = true
    )
    {
        var db = Fixture.CreateContext(pooled);
        await db.Database.BeginTransactionAsync(isolation, AbortToken);

        return db;
    }

    protected async Task<LockCustomer> InsertCustomerAsync()
    {
        await using var db = Fixture.CreateContext();
        var customer = new LockCustomer();
        db.Add(customer);
        await db.SaveChangesAsync(AbortToken);

        return customer;
    }

    protected async Task<LockOrder> InsertOrderAsync(
        LockCustomer? customer = null,
        string? code = null,
        string tenantId = RowLockDbContext.DefaultTenant
    )
    {
        customer ??= await InsertCustomerAsync();
        await using var db = Fixture.CreateContext();

        var order = new LockOrder
        {
            CustomerId = customer.Id,
            Code = code ?? Guid.NewGuid().ToString("N"),
            TenantId = tenantId,
            Lines = [new(), new()],
        };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);

        return order;
    }

    protected static Task<int> SetQuantityAsync(RowLockDbContext db, Guid orderId, int quantity)
    {
        return db
            .Orders.IgnoreQueryFilters()
            .Where(x => x.Id == orderId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Quantity, quantity), AbortToken);
    }

    protected Task<bool> CanUpdateOrderAsync(Guid orderId, int quantity = 1, bool commit = false)
    {
        return SucceedsWithoutWaitingAsync(db => SetQuantityAsync(db, orderId, quantity), commit);
    }

    protected Task<bool> CanLockForUpdateAsync(Guid orderId)
    {
        return SucceedsWithoutWaitingAsync(db =>
            db.Orders.Where(x => x.Id == orderId).ForUpdate().ToListAsync(AbortToken)
        );
    }

    /// <summary>Runs a statement in its own transaction whose lock timeout turns any wait into a failure.</summary>
    protected async Task<bool> SucceedsWithoutWaitingAsync<T>(
        Func<RowLockDbContext, Task<T>> statement,
        bool commit = false
    )
    {
        // SQL Server keeps the timeout on the session, and the pool resets a session only with its next request. The reset
        // then runs under that timeout and fails on any lock it meets, so the session must end with this method.
        await using var db = await BeginAsync(pooled: false);
        await db.Database.ExecuteSqlRawAsync(Fixture.ShortestLockTimeoutSql, AbortToken);

        try
        {
            await statement(db);
        }
        catch (Exception exception) when (RelationalFaults.IsLockNotAvailable(exception))
        {
            return false;
        }

        if (commit)
        {
            await db.Database.CommitTransactionAsync(AbortToken);
        }

        return true;
    }

    private async Task WaitUntilBlockedAsync()
    {
        await using var db = Fixture.CreateContext();

        // The server reports the wait, so the loop ends on a fact instead of an elapsed time.
        while (await db.Database.SqlQueryRaw<int>(Fixture.BlockedSessionsSql).SingleAsync(AbortToken) == 0)
        {
            AbortToken.ThrowIfCancellationRequested();
        }
    }
}

public interface IRowLockFixture
{
    /// <summary>Whether a shared lock and an update lock on one row can coexist.</summary>
    bool UpdateLockAdmitsSharedReaders { get; }

    /// <summary>Makes the session fail instead of waiting for a lock.</summary>
    string ShortestLockTimeoutSql { get; }

    /// <summary>Counts the sessions of this database that wait for a lock, as a column named <c>Value</c>.</summary>
    string BlockedSessionsSql { get; }

    /// <summary>Creates a context; without pooling its session ends when the context is disposed.</summary>
    RowLockDbContext CreateContext(bool pooled = true);
}

[UsedImplicitly]
public sealed class PostgreSqlRowLockFixture : HeadlessPostgreSqlFixture, IRowLockFixture
{
    public bool UpdateLockAdmitsSharedReaders => false;

    // Zero turns the PostgreSQL timeout off, so one millisecond is the shortest.
    public string ShortestLockTimeoutSql => "SET LOCAL lock_timeout = '1ms'";

    public string BlockedSessionsSql => """
        SELECT count(*)::int AS "Value" FROM pg_stat_activity
        WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0
        """;

    public RowLockDbContext CreateContext(bool pooled = true)
    {
        return new(
            new DbContextOptionsBuilder<RowLockDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = pooled }.ConnectionString)
                .UsePostgreSqlRowLocks()
                .Options
        );
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }
}

/// <summary>SQL Server 2022 itself, because Azure SQL Edge does not prove its locking.</summary>
public abstract class SqlServerRowLockFixture(bool rowVersioning) : HeadlessSqlServerFixture, IRowLockFixture
{
    protected override string Image => TestImages.MsSqlServer;

    public bool UpdateLockAdmitsSharedReaders => true;

    public string ShortestLockTimeoutSql => "SET LOCK_TIMEOUT 0";

    public string BlockedSessionsSql =>
        "SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0";

    public RowLockDbContext CreateContext(bool pooled = true)
    {
        return new(
            new DbContextOptionsBuilder<RowLockDbContext>()
                .UseSqlServer(new SqlConnectionStringBuilder(ConnectionString) { Pooling = pooled }.ConnectionString)
                .UseSqlServerRowLocks()
                .Options
        );
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            rowVersioning
                ? "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE"
                : "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE",
            TestContext.Current.CancellationToken
        );
        await db.Database.ExecuteSqlRawAsync(
            "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON",
            TestContext.Current.CancellationToken
        );
    }
}

[UsedImplicitly]
public sealed class SqlServerLockingRowLockFixture() : SqlServerRowLockFixture(rowVersioning: false);

[UsedImplicitly]
public sealed class SqlServerVersioningRowLockFixture() : SqlServerRowLockFixture(rowVersioning: true);

public sealed class PostgreSqlRowLockTests(PostgreSqlRowLockFixture fixture)
    : RowLockTests<PostgreSqlRowLockFixture>(fixture),
        IClassFixture<PostgreSqlRowLockFixture>
{
    [Fact]
    public async Task should_admit_a_child_of_a_row_locked_without_its_key()
    {
        var customer = await InsertCustomerAsync();
        await using var holder = await BeginAsync();
        await holder.Customers.Where(x => x.Id == customer.Id).ForNoKeyUpdate().SingleAsync(AbortToken);

        (await SucceedsWithoutWaitingAsync(db => _InsertChildAsync(db, customer))).Should().BeTrue();
        (
            await SucceedsWithoutWaitingAsync(db =>
                db.Customers.Where(x => x.Id == customer.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Visits, 1), AbortToken)
            )
        )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_hold_a_child_of_a_row_locked_for_update()
    {
        var customer = await InsertCustomerAsync();
        await using var holder = await BeginAsync();
        await holder.Customers.Where(x => x.Id == customer.Id).ForUpdate().SingleAsync(AbortToken);

        (await SucceedsWithoutWaitingAsync(db => _InsertChildAsync(db, customer))).Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_an_ambient_transaction_the_connection_ignores()
    {
        await using var db = new RowLockDbContext(
            new DbContextOptionsBuilder<RowLockDbContext>()
                .UseNpgsql(Fixture.ConnectionString + ";Enlist=false")
                .UsePostgreSqlRowLocks()
                .Options
        );
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        var query = () => db.Orders.ForUpdate().ToListAsync(AbortToken);

        await query.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs an active transaction*");
    }

    private static Task<int> _InsertChildAsync(RowLockDbContext db, LockCustomer customer)
    {
        db.Add(new LockOrder { CustomerId = customer.Id, Code = "child" });

        return db.SaveChangesAsync(AbortToken);
    }
}

public sealed class SqlServerLockingRowLockTests(SqlServerLockingRowLockFixture fixture)
    : RowLockTests<SqlServerLockingRowLockFixture>(fixture),
        IClassFixture<SqlServerLockingRowLockFixture>;

public sealed class SqlServerVersioningRowLockTests(SqlServerVersioningRowLockFixture fixture)
    : RowLockTests<SqlServerVersioningRowLockFixture>(fixture),
        IClassFixture<SqlServerVersioningRowLockFixture>
{
    [Fact]
    public async Task should_read_past_the_snapshot_or_report_the_conflict()
    {
        var order = await InsertOrderAsync();
        await using var db = await BeginAsync(IsolationLevel.Snapshot);
        var query = db.Orders.AsNoTracking().Where(x => x.Id == order.Id);
        await query.SingleAsync(AbortToken);
        (await CanUpdateOrderAsync(order.Id, quantity: 42, commit: true)).Should().BeTrue();

        (await query.SingleAsync(AbortToken)).Quantity.Should().Be(0);
        (await query.ForShare().SingleAsync(AbortToken)).Quantity.Should().Be(42);
        (await query.ForUpdate(RowLockWait.SkipLocked).SingleAsync(AbortToken)).Quantity.Should().Be(42);

        var conflict = await FluentActions
            .Awaiting(() => query.ForUpdate().SingleAsync(AbortToken))
            .Should()
            .ThrowAsync<Exception>();
        RelationalFaults.IsConcurrencyConflict(conflict.Which).Should().BeTrue();
    }
}

public sealed class SqliteRowLockTests : TestBase
{
    [Fact]
    public async Task should_refuse_a_row_lock_inside_a_transaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new RowLockDbContext(
            new DbContextOptionsBuilder<RowLockDbContext>().UseSqlite(connection).Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        var query = () => db.Orders.ForUpdate().ToListAsync(AbortToken);

        await query.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be translated*");
    }
}
