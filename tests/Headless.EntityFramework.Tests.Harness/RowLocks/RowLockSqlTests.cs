// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests.RowLocks;

/// <summary>
/// The query shapes every row-lock provider accepts and refuses, checked on the generated SQL without a database.
/// </summary>
public abstract class RowLockSqlTests : TestBase
{
    private static readonly Func<RowLockDbContext, Guid, IAsyncEnumerable<LockOrder>> _CompiledLock =
        EF.CompileAsyncQuery((RowLockDbContext db, Guid id) => db.Orders.Where(x => x.Id == id).ForUpdate());

    private static readonly Func<RowLockDbContext, RowLockWait, IAsyncEnumerable<LockOrder>> _CompiledWait =
        EF.CompileAsyncQuery((RowLockDbContext db, RowLockWait wait) => db.Orders.ForUpdate(wait));

    private static readonly Func<RowLockDbContext, Guid, IAsyncEnumerable<LockOrder>> _CompiledUndefinedWait =
        EF.CompileAsyncQuery(
            (RowLockDbContext db, Guid id) => db.Orders.Where(x => x.Id == id).ForUpdate((RowLockWait)9)
        );

    /// <summary>The SQL that makes <c>ForUpdate</c> lock the queried table.</summary>
    protected abstract string UpdateLockSql { get; }

    protected abstract void Configure(DbContextOptionsBuilder<RowLockDbContext> builder, bool enableRowLocks);

    protected RowLockDbContext CreateContext(
        bool enableRowLocks = true,
        Action<DbContextOptionsBuilder<RowLockDbContext>>? configure = null
    )
    {
        var builder = new DbContextOptionsBuilder<RowLockDbContext>();
        Configure(builder, enableRowLocks);
        configure?.Invoke(builder);

        return new(builder.Options);
    }

    public static TheoryData<string> RefusedShapes => [.. _RefusedShapes.Keys];

    private static readonly Dictionary<string, Func<RowLockDbContext, object?>> _RefusedShapes = new(
        StringComparer.Ordinal
    )
    {
        ["union after"] = db => db.Orders.ForUpdate().Union(db.Orders).ToList(),
        ["concat before"] = db => db.Orders.Concat(db.Orders).ForUpdate().ToList(),
        ["except after"] = db => db.Orders.ForUpdate().Except(db.Orders).ToList(),
        ["intersect after"] = db => db.Orders.ForUpdate().Intersect(db.Orders).ToList(),
        ["distinct before"] = db => db.Orders.Distinct().ForUpdate().ToList(),
        ["distinct after"] = db => db.Orders.ForUpdate().Select(x => x.Code).Distinct().ToList(),
        ["group by"] = db => db.Orders.ForUpdate().GroupBy(x => x.Code).Select(x => x.Key).ToList(),
        ["count"] = db => db.Orders.ForUpdate().Count(),
        ["any"] = db => db.Orders.ForUpdate().Any(),
        ["sum"] = db => db.Orders.ForUpdate().Sum(x => x.Quantity),
        ["split query before"] = db => db.Orders.AsSplitQuery().Include(x => x.Lines).ForUpdate().ToList(),
        ["split query after"] = db => db.Orders.ForUpdate().Include(x => x.Lines).AsSplitQuery().ToList(),
        ["another entity before"] = db => db.Orders.Select(x => x.Customer!).ForUpdate().ToList(),
        ["children before"] = db => db.Orders.SelectMany(x => x.Lines).ForUpdate().ToList(),
        ["right join"] = db =>
            db.Orders.ForUpdate().RightJoin(db.Customers, x => x.CustomerId, x => x.Id, (x, y) => y.Id).ToList(),
        ["joined side"] = db =>
            db.Customers.Join(db.Orders.ForUpdate(), x => x.Id, x => x.CustomerId, (x, y) => y.Id).ToList(),
        ["subquery"] = db => db.Customers.Where(x => db.Orders.ForUpdate().Any(y => y.CustomerId == x.Id)).ToList(),
        ["two locks"] = db => db.Orders.ForUpdate().ForShare().ToList(),
        ["raw sql"] = db => db.Orders.FromSqlRaw("SELECT * FROM LockOrders").ForUpdate().ToList(),
        ["view"] = db => db.Summaries.ForUpdate().ToList(),
        ["table per type"] = db => db.Shapes.ForUpdate().ToList(),
        ["table per type, derived"] = db => db.Shapes.OfType<LockCircle>().ForUpdate().ToList(),
        ["execute update"] = db => db.Orders.ForUpdate().ExecuteUpdate(x => x.SetProperty(y => y.Quantity, 1)),
        ["execute delete"] = db => db.Orders.ForUpdate().ExecuteDelete(),
    };

    [Theory]
    [MemberData(nameof(RefusedShapes))]
    public void should_refuse_a_query_whose_rows_cannot_be_locked(string shape)
    {
        using var db = CreateContext(configure: x => x.AddInterceptors(new UnreachableDatabase()));

        var query = () => _RefusedShapes[shape](db);

        // The refusal must be the row lock's own, not a translation failure that would come anyway.
        query
            .Should()
            .Throw<InvalidOperationException>()
            .Which.Message.Should()
            .MatchRegex("For(Update|Share)|row lock")
            .And.NotContain("could not be translated");
    }

    [Fact]
    public async Task should_refuse_to_run_outside_a_transaction()
    {
        await using var db = CreateContext(configure: x => x.AddInterceptors(new UnreachableDatabase()));

        // An interceptor that runs first, such as one that adds a trace comment, must not hide the lock.
        var builder = new DbContextOptionsBuilder<RowLockDbContext>();
        builder.AddInterceptors(new CommandRecorder("/* trace */ "));
        Configure(builder, enableRowLocks: true);
        builder.AddInterceptors(new UnreachableDatabase());
        await using var traced = new RowLockDbContext(builder.Options);

        var async = () => db.Orders.ForUpdate().ToListAsync(AbortToken);
        var commented = () => traced.Orders.ForUpdate().ToListAsync(AbortToken);
        var sync = () => db.Orders.ForShare().Select(x => x.Id).ToList();
        var unlocked = () => db.Orders.TagWith("report").ToListAsync(AbortToken);

        await async.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs an active transaction*");
        await commented.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs an active transaction*");
        sync.Should().Throw<InvalidOperationException>().WithMessage("*needs an active transaction*");
        await unlocked.Should().ThrowAsync<DatabaseReachedException>();
    }

    [Fact]
    public void should_refuse_a_context_that_did_not_enable_row_locks()
    {
        using var db = CreateContext(enableRowLocks: false);

        var query = () => db.Orders.ForUpdate().ToQueryString();

        query.Should().Throw<InvalidOperationException>().WithMessage("*ForUpdate*could not be translated*");
    }

    [Fact]
    public void should_refuse_a_source_that_is_not_an_entity_framework_query()
    {
        var query = () => new List<LockOrder>().AsQueryable().ForUpdate();

        query.Should().Throw<InvalidOperationException>().WithMessage("*needs an Entity Framework Core query*");
    }

    [Fact]
    public void should_reject_an_undefined_wait()
    {
        using var db = CreateContext();

        var query = () => db.Orders.ForUpdate((RowLockWait)9);

        query.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_leave_a_query_without_a_lock_unchanged()
    {
        using var enabled = CreateContext();
        using var plain = CreateContext(enableRowLocks: false);

        enabled
            .Orders.Include(x => x.Lines)
            .Take(3)
            .ToQueryString()
            .Should()
            .Be(plain.Orders.Include(x => x.Lines).Take(3).ToQueryString());
    }

    [Fact]
    public void should_keep_one_command_when_the_context_splits_queries_by_default()
    {
        using var db = CreateContext(configure: SplitQueries);

        db.Orders.Include(x => x.Lines).ForUpdate().ToQueryString().Should().NotContain("split");
    }

    [Fact]
    public void should_accept_repeated_registration()
    {
        using var db = CreateContext(configure: x => Configure(x, enableRowLocks: true));

        db.Orders.ForUpdate().ToQueryString().Should().Be(Sql(x => x.Orders.ForUpdate()));
    }

    [Fact]
    public async Task should_lock_in_a_compiled_query_with_a_constant_wait()
    {
        var recorder = new CommandRecorder();
        var builder = new DbContextOptionsBuilder<RowLockDbContext>();
        builder.AddInterceptors(recorder);
        Configure(builder, enableRowLocks: true);
        builder.AddInterceptors(new UnreachableDatabase());
        await using var db = new RowLockDbContext(builder.Options);

        var constant = async () => await _CompiledLock(db, Guid.Empty).ToListAsync(AbortToken);
        var parameter = async () => await _CompiledWait(db, RowLockWait.NoWait).ToListAsync(AbortToken);

        var undefined = async () => await _CompiledUndefinedWait(db, Guid.Empty).ToListAsync(AbortToken);

        await constant.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs an active transaction*");
        await parameter.Should().ThrowAsync<InvalidOperationException>().WithMessage("*must be a constant*");
        await undefined.Should().ThrowAsync<ArgumentException>();
        recorder.Commands.Should().ContainSingle().Which.Should().Contain(UpdateLockSql);
    }

    protected abstract void SplitQueries(DbContextOptionsBuilder<RowLockDbContext> builder);

    protected string Sql(Func<RowLockDbContext, IQueryable<object>> query)
    {
        using var db = CreateContext();

        return query(db).ToQueryString();
    }

    protected sealed class DatabaseReachedException() : InvalidOperationException("The query reached the database.");

    /// <summary>Records each command before the row-lock check sees it, after adding a prefix to it.</summary>
    private sealed class CommandRecorder(string prefix = "") : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
#pragma warning disable CA2100 // False positive: the text is EF Core's own command behind a constant test prefix.
            command.CommandText = prefix + command.CommandText;
#pragma warning restore CA2100
            Commands.Add(command.CommandText);

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Lets commands run up to the driver without a server, and fails the ones that get there.</summary>
    protected sealed class UnreachableDatabase : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            return InterceptionResult.Suppress();
        }

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult(InterceptionResult.Suppress());
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            throw new DatabaseReachedException();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            throw new DatabaseReachedException();
        }
    }
}
