// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The refusals and outcomes of <c>RunOrConflictAsync</c>. SQLite reports no constraint name, so the block throws the
/// violation the way Npgsql reports one; the integration tests race real inserts.
/// </summary>
public sealed class RunOrConflictTests : TestBase
{
    private const string _Constraint = "IX_Slots_Name";
    private static readonly ErrorDescriptor _Taken = new("slots:taken", "The slot is taken.");

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _services = new ServiceCollection().AddUnitOfWork().BuildServiceProvider();
    private int _resolverCalls;

    private IUnitOfWorkFactory Factory => _services.GetRequiredService<IUnitOfWorkFactory>();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await _connection.OpenAsync(AbortToken);
        await using var db = _CreateContext();
        await db.Database.EnsureCreatedAsync(AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_commit_and_return_the_result_when_nothing_is_violated()
    {
        await using var db = _CreateContext();

        var name = await Factory.RunOrConflictAsync(
            db,
            async (_, ct) =>
            {
                db.Slots.Add(new Slot { Name = "free" });
                await db.SaveChangesAsync(ct);
                return "free";
            },
            _Constraint,
            _ResolveAsync,
            AbortToken
        );

        name.Should().Be("free");
        _resolverCalls.Should().Be(0);
        await using var read = _CreateContext();
        (await read.Slots.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_resolve_after_the_rollback_on_an_empty_tracker()
    {
        await using var db = _CreateContext();
        var violation = _Violation();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                async (_, ct) =>
                {
                    db.Slots.Add(new Slot { Name = "lost" });
                    await db.SaveChangesAsync(ct);
                    throw violation;
                },
                _Constraint,
                async (context, ct) =>
                {
                    context.Should().BeSameAs(db);
                    ct.Should().Be(cancellation.Token);
                    context.ChangeTracker.Entries().Should().BeEmpty();
                    context.Database.CurrentTransaction.Should().BeNull();
                    context.UnitOfWork().Should().BeNull();
                    (await context.Slots.AnyAsync(ct)).Should().BeFalse("the lost row was rolled back");
                    return _Taken;
                },
                cancellation.Token
            );

        var conflict = (await run.Should().ThrowAsync<ConflictException>()).Which;
        conflict.Errors.Should().ContainSingle().Which.Should().BeSameAs(_Taken);
        conflict.InnerException.Should().BeSameAs(violation);
    }

    [Fact]
    public async Task should_keep_the_original_exception_when_the_resolver_declines()
    {
        await using var db = _CreateContext();
        var violation = _Violation();

        var run = async () => await _RunFailingAsync(db, violation, resolution: null);

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
        _resolverCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_the_original_exception_when_another_constraint_is_violated()
    {
        await using var db = _CreateContext();
        var violation = _Violation("IX_Slots_Other");

        var run = async () => await _RunFailingAsync(db, violation);

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
        _resolverCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_keep_the_conflict_the_block_already_described()
    {
        await using var db = _CreateContext();
        var described = new ConflictException(new ErrorDescriptor("slots:own", "Own."), _Violation());

        var run = async () => await _RunFailingAsync(db, described);

        (await run.Should().ThrowAsync<ConflictException>()).Which.Should().BeSameAs(described);
        _resolverCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_skip_the_resolver_when_the_rollback_fails()
    {
        await using var db = _CreateContext(new FaultingTransactionInterceptor { FailRollback = true });
        var violation = _Violation();

        var run = async () => await _RunFailingAsync(db, violation);

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
        _resolverCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_skip_the_resolver_when_the_commit_reports_the_violation()
    {
        var violation = new FakePostgresException("23505", _Constraint);
        await using var db = _CreateContext(new FaultingTransactionInterceptor { CommitFault = violation });

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                static (_, _) => Task.CompletedTask,
                _Constraint,
                _ResolveAsync,
                AbortToken
            );

        await run.Should().ThrowAsync<DbException>();
        _resolverCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_let_a_resolver_failure_reach_the_caller()
    {
        await using var db = _CreateContext();

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                (_, _) => throw _Violation(),
                _Constraint,
                static (_, _) => throw new OperationCanceledException(),
                AbortToken
            );

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_reject_an_ambient_unit_and_leave_it_to_its_owner()
    {
        await using var db = _CreateContext();
        await using var owner = await Factory.BeginAsync(db, AbortToken);
        db.Slots.Add(new Slot { Name = "owner" });

        var run = async () => await _RunFailingAsync(db, _Violation());

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*requires its own transaction*");
        _resolverCalls.Should().Be(0);
        owner.State.Should().Be(UnitOfWorkState.Active);
        db.ChangeTracker.Entries().Should().ContainSingle();
        await db.SaveChangesAsync(AbortToken);
        await owner.CompleteAsync(AbortToken);
        (await db.Slots.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_a_context_that_already_tracks_entities_and_keep_them()
    {
        await using var db = _CreateContext();
        db.Slots.Add(new Slot { Name = "pending" });
        var ran = false;

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                (_, _) =>
                {
                    ran = true;
                    return Task.CompletedTask;
                },
                _Constraint,
                _ResolveAsync,
                AbortToken
            );

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tracks no entities*");
        ran.Should().BeFalse();
        db.ChangeTracker.Entries().Should().ContainSingle();
    }

    private Task _RunFailingAsync(SlotDbContext db, Exception fault, ErrorDescriptor? resolution)
    {
        return Factory.RunOrConflictAsync(
            db,
            (_, _) => throw fault,
            _Constraint,
            (_, _) =>
            {
                _resolverCalls++;
                return Task.FromResult(resolution);
            },
            AbortToken
        );
    }

    private Task _RunFailingAsync(SlotDbContext db, Exception fault)
    {
        return _RunFailingAsync(db, fault, _Taken);
    }

    private Task<ErrorDescriptor?> _ResolveAsync(SlotDbContext db, CancellationToken cancellationToken)
    {
        _resolverCalls++;

        return Task.FromResult<ErrorDescriptor?>(_Taken);
    }

    private static DbUpdateException _Violation(string constraintName = _Constraint)
    {
        return new("save failed", new FakePostgresException("23505", constraintName));
    }

    private SlotDbContext _CreateContext(params IInterceptor[] interceptors)
    {
        return new(
            new DbContextOptionsBuilder<SlotDbContext>().UseSqlite(_connection).AddInterceptors(interceptors).Options
        );
    }

    private sealed class FaultingTransactionInterceptor : DbTransactionInterceptor
    {
        public bool FailRollback { get; init; }

        public Exception? CommitFault { get; init; }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            return FailRollback ? throw new InvalidOperationException("rollback failed") : new(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            return CommitFault is null ? new(result) : throw CommitFault;
        }
    }

    private sealed class FakePostgresException(string sqlState, string constraintName)
        : DbException("fake PostgreSQL failure")
    {
        public override string SqlState { get; } = sqlState;

        public string ConstraintName { get; } = constraintName;
    }

    private sealed class Slot
    {
        public int Id { get; set; }

        public required string Name { get; set; }
    }

    private sealed class SlotDbContext(DbContextOptions<SlotDbContext> options) : DbContext(options)
    {
        public DbSet<Slot> Slots => Set<Slot>();
    }
}
