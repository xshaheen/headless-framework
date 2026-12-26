// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The refusals and outcomes of <c>RunOrConflictAsync</c> and <c>RunOrResolveAsync</c>. SQLite reports no constraint
/// name, so a named violation is thrown the way Npgsql reports one; the integration tests race real inserts.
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
        conflict.Error.Should().Be(Error.Conflict(_Taken));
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
        var described = Error.Conflict("slots:own", "Own.").ToException(_Violation());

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

        (await run.Should().ThrowAsync<DbException>()).Which.Should().BeSameAs(violation);
        _resolverCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_return_the_value_the_resolver_found_when_the_engine_reports_no_name()
    {
        await using (var winning = _CreateContext())
        {
            winning.Slots.Add(new Slot { Name = "taken" });
            await winning.SaveChangesAsync(AbortToken);
        }

        await using var db = _CreateContext();
        ConstraintViolation? seen = null;

        var slot = await Factory.RunOrResolveAsync(
            db,
            async (_, ct) =>
            {
                var added = new Slot { Name = "taken" };
                db.Slots.Add(added);
                await db.SaveChangesAsync(ct);
                return added;
            },
            async (context, violation, ct) =>
            {
                seen = violation;
                context.ChangeTracker.Entries().Should().BeEmpty();
                return await context.Slots.SingleAsync(x => x.Name == "taken", ct);
            },
            AbortToken
        );

        slot.Id.Should().Be(1);
        seen!.Kind.Should().Be(ConstraintViolationKind.Unique);
        seen.ConstraintName.Should().BeNull();
        seen.Entries.Should().BeEmpty("they hold the losing entity");
    }

    [Theory]
    [InlineData("IX_Slots_Name", "slots:name")]
    [InlineData("IX_Slots_Other", "slots:other")]
    public async Task should_let_one_resolver_answer_each_constraint_with_its_own_error(string constraint, string code)
    {
        await using var db = _CreateContext();
        var violation = _Violation(constraint);

        var run = async () =>
            await Factory.RunOrResolveAsync<SlotDbContext, int>(
                db,
                (_, _) => throw violation,
                static (_, violation, _) =>
                    Task.FromResult<ConstraintResolution<int>?>(
                        violation.ConstraintName is _Constraint
                            ? Error.Conflict("slots:name", "Taken.")
                            : Error.NotFound("slots:other", "1")
                    ),
                AbortToken
            );

        var thrown = (await run.Should().ThrowAsync<ErrorException>()).Which;
        thrown.InnerException.Should().BeSameAs(violation);

        if (constraint is _Constraint)
        {
            thrown.Should().BeOfType<ConflictException>().Which.Error.Should().Be(Error.Conflict(code, "Taken."));
        }
        else
        {
            thrown.Should().BeOfType<NotFoundException>();
        }
    }

    [Fact]
    public async Task should_keep_the_original_exception_when_the_general_resolver_declines()
    {
        await using var db = _CreateContext();
        var violation = _Violation();

        var run = async () =>
            await Factory.RunOrResolveAsync<SlotDbContext, int>(
                db,
                (_, _) => throw violation,
                static (_, _, _) => Task.FromResult<ConstraintResolution<int>?>(null),
                AbortToken
            );

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
    }

    [Theory]
    [InlineData("IX_Slots_Name")]
    [InlineData("IX_Slots_Other")]
    public async Task should_keep_the_original_exception_when_the_resolver_finds_no_row(string constraint)
    {
        await using var db = _CreateContext();
        var violation = _Violation(constraint);

        var run = async () =>
            await Factory.RunOrResolveAsync<SlotDbContext, Slot>(
                db,
                (_, _) => throw violation,
                // Every arm is a Slot or null, so the compiler converts a null Slot.
                static async (context, violation, ct) =>
                    violation.ConstraintName switch
                    {
                        _Constraint => await context.Slots.SingleOrDefaultAsync(x => x.Name == "gone", ct),
                        _ => null,
                    },
                AbortToken
            );

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
    }

    [Fact]
    public async Task should_keep_the_original_exception_when_the_resolver_finds_no_id()
    {
        await using var db = _CreateContext();
        var violation = _Violation();

        var run = async () =>
            await Factory.RunOrResolveAsync<SlotDbContext, int>(
                db,
                (_, _) => throw violation,
                static async (context, _, ct) =>
                    await context.Slots.Where(x => x.Name == "gone").Select(x => (int?)x.Id).SingleOrDefaultAsync(ct)
                        is { } id
                        ? id
                        : null,
                AbortToken
            );

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(violation);
    }

    [Fact]
    public void should_refuse_a_null_value_in_the_constructor()
    {
        var create = () => new ConstraintResolution<IDisposable>((IDisposable)null!);

        create.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_resolve_once_when_a_replay_ends_in_the_violation()
    {
        await using var db = new SlotDbContext(
            new DbContextOptionsBuilder<SlotDbContext>()
                .UseSqlite(_connection, sqlite => sqlite.ExecutionStrategy(value => new RetryingStrategy(value)))
                .Options
        );
        var attempts = 0;

        var name = await Factory.RunOrResolveAsync<SlotDbContext, string>(
            db,
            (_, _) =>
            {
                db.Slots.Add(new Slot { Name = "pending" });
                throw ++attempts == 1 ? new TransientFaultException() : _Violation();
            },
            async (context, _, ct) =>
            {
                _resolverCalls++;
                return (await context.Slots.CountAsync(ct)).ToString(CultureInfo.InvariantCulture);
            },
            AbortToken
        );

        name.Should().Be("0");
        attempts.Should().Be(2);
        _resolverCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_offer_a_fault_that_is_no_constraint_violation_to_the_resolver()
    {
        await using var db = _CreateContext();
        var fault = new DbUpdateException("save failed", new FakePostgresException("42P01", ""));

        var run = async () =>
            await Factory.RunOrResolveAsync<SlotDbContext, int>(
                db,
                (_, _) => throw fault,
                (_, _, _) =>
                {
                    _resolverCalls++;
                    return Task.FromResult<ConstraintResolution<int>?>(1);
                },
                AbortToken
            );

        (await run.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(fault);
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
        await Factory.RunAsync(
            db,
            async (owner, _) =>
            {
                db.Slots.Add(new Slot { Name = "owner" });

                var run = async () => await _RunFailingAsync(db, _Violation());

                await run.Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("*requires its own transaction*");
                _resolverCalls.Should().Be(0);
                owner.State.Should().Be(UnitOfWorkState.Active);
                db.ChangeTracker.Entries().Should().ContainSingle();
                await db.SaveChangesAsync(AbortToken);
            },
            AbortToken
        );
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

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unsaved changes to 1 entity (Slot)*");
        ran.Should().BeFalse();
        db.ChangeTracker.Entries().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_name_the_open_transaction_before_the_tracked_entities(bool resolves)
    {
        await using var db = _CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        db.Slots.Add(new Slot { Name = "pending" });

        var run = async () =>
        {
            if (!resolves)
            {
                await _RunFailingAsync(db, _Violation());
                return;
            }

            await Factory.RunOrResolveAsync<SlotDbContext, string>(
                db,
                (_, _) => Task.FromResult("unused"),
                (_, _, _) => Task.FromResult<ConstraintResolution<string>?>(null),
                AbortToken
            );
        };

        await run.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("The DbContext already has an active transaction.*");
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

    private sealed class TransientFaultException : Exception;

    private sealed class RetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientFaultException;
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

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Slot>().HasIndex(x => x.Name).IsUnique();
        }
    }
}
