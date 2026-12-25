// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Races two inserts on each engine and proves that <c>RunOrConflictAsync</c> and
/// <c>RunOrResolveAsync</c> resolve the loser from the committed winner, after its own transaction rolled back.
/// </summary>
public abstract class RunOrConflictRaceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IUniqueConflictFixture
{
    private readonly ServiceProvider _services = new ServiceCollection().AddUnitOfWork().BuildServiceProvider();

    protected TFixture Fixture => fixture;

    protected IUnitOfWorkFactory Factory => _services.GetRequiredService<IUnitOfWorkFactory>();

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_resolve_the_lost_insert_from_the_committed_winner()
    {
        var email = _NewValue();
        var winner = new Member { Email = email, Code = _NewValue() };
        var loser = new Member { Email = email, Code = _NewValue() };
        var earlier = new Member { Email = _NewValue(), Code = _NewValue() };
        await using var db = fixture.CreateContext();

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                async (_, ct) =>
                {
                    (await db.Members.AnyAsync(x => x.Email == email, ct)).Should().BeFalse();
                    db.Members.Add(earlier);
                    await db.SaveChangesAsync(ct);
                    await _LoseRaceAsync(db, loser, winner, ct);
                },
                UniqueConflictDbContext.EmailIndex,
                async (context, ct) =>
                {
                    context.ChangeTracker.Entries().Should().BeEmpty();
                    context.Database.CurrentTransaction.Should().BeNull();
                    (await context.Members.AnyAsync(x => x.Id == earlier.Id, ct)).Should().BeFalse("it rolled back");
                    var taken = await context.Members.SingleAsync(x => x.Email == email, ct);
                    return new ErrorDescriptor("members:email_taken", taken.Id.ToString());
                },
                AbortToken
            );

        var conflict = (await run.Should().ThrowAsync<ConflictException>()).Which;
        conflict.Error.Should().Be(Error.Conflict("members:email_taken", winner.Id.ToString()));
        conflict.InnerException.Should().BeOfType<DbUpdateException>();
    }

    [Fact]
    public async Task should_return_the_committed_winner_to_the_writer_that_lost()
    {
        var email = _NewValue();
        var winner = new Member { Email = email, Code = _NewValue() };
        var loser = new Member { Email = email, Code = _NewValue() };
        await using var db = fixture.CreateContext();

        var member = await Factory.RunOrResolveAsync(
            db,
            async (_, ct) =>
            {
                await _LoseRaceAsync(db, loser, winner, ct);
                return loser;
            },
            async (context, violation, ct) =>
                violation.ConstraintName switch
                {
                    UniqueConflictDbContext.EmailIndex => await context.Members.SingleOrDefaultAsync(
                        x => x.Email == email,
                        ct
                    ),
                    UniqueConflictDbContext.CodeKey => Error.Conflict("members:code_taken", "The code is taken."),
                    _ => null,
                },
            AbortToken
        );

        member.Id.Should().Be(winner.Id);
        await using var read = fixture.CreateContext();
        (await read.Members.CountAsync(x => x.Email == email, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_never_show_the_resolver_the_losing_entity_that_shares_the_winners_key()
    {
        var id = Guid.NewGuid();
        var winner = new Member
        {
            Id = id,
            Email = _NewValue(),
            Code = _NewValue(),
        };
        var loser = new Member
        {
            Id = id,
            Email = _NewValue(),
            Code = _NewValue(),
        };
        await using var db = fixture.CreateContext();

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                async (_, ct) => await _LoseRaceAsync(db, loser, winner, ct),
                UniqueConflictDbContext.PrimaryKey,
                async (context, ct) =>
                {
                    // Find answers from the change tracker first, so a loser still tracked would be returned here.
                    var taken = await context.Members.FindAsync([id], ct);
                    return new ErrorDescriptor("members:id_taken", taken!.Email);
                },
                AbortToken
            );

        var conflict = (await run.Should().ThrowAsync<ConflictException>()).Which;
        conflict.Error.Should().Be(Error.Conflict("members:id_taken", winner.Email));
    }

    [Fact]
    public async Task should_keep_the_original_exception_when_the_constraint_is_not_the_named_one()
    {
        var code = _NewValue();
        var resolved = false;
        await using var db = fixture.CreateContext();

        var run = async () =>
            await Factory.RunOrConflictAsync(
                db,
                async (_, ct) =>
                    await _LoseRaceAsync(
                        db,
                        new Member { Email = _NewValue(), Code = code },
                        new Member { Email = _NewValue(), Code = code },
                        ct
                    ),
                UniqueConflictDbContext.EmailIndex,
                (_, _) =>
                {
                    resolved = true;
                    return Task.FromResult<ErrorDescriptor?>(null);
                },
                AbortToken
            );

        await run.Should().ThrowAsync<DbUpdateException>();
        resolved.Should().BeFalse();
    }

    /// <summary>
    /// Holds the winner's insert uncommitted while the loser's insert is in flight, then commits the winner. Whether
    /// the loser reaches the index before or after that commit, it must lose.
    /// </summary>
    private async Task _LoseRaceAsync(
        UniqueConflictDbContext losing,
        Member loser,
        Member winner,
        CancellationToken cancellationToken
    )
    {
        await using var winning = fixture.CreateContext();
        await using var transaction = await winning.Database.BeginTransactionAsync(cancellationToken);
        winning.Members.Add(winner);
        await winning.SaveChangesAsync(cancellationToken);

        losing.Members.Add(loser);
        var save = losing.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await save;
    }

    private static string _NewValue() => Guid.NewGuid().ToString("N");
}

public sealed class PostgreSqlRunOrConflictRaceTests(PostgreSqlUniqueConflictFixture fixture)
    : RunOrConflictRaceTests<PostgreSqlUniqueConflictFixture>(fixture),
        IClassFixture<PostgreSqlUniqueConflictFixture>
{
    [Fact]
    public async Task should_resolve_a_deferred_constraint_the_block_checks_before_it_returns()
    {
        await using var db = Fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS deferred_slots (
                owner integer NOT NULL,
                name text NOT NULL,
                CONSTRAINT uq_deferred_slots_name UNIQUE (name) DEFERRABLE INITIALLY DEFERRED
            );
            TRUNCATE deferred_slots;
            INSERT INTO deferred_slots (owner, name) VALUES (1, 'taken');
            """,
            AbortToken
        );
        var inserted = false;

        var owner = await Factory.RunOrResolveAsync(
            db,
            async (_, ct) =>
            {
                await db.Database.ExecuteSqlRawAsync("INSERT INTO deferred_slots VALUES (2, 'taken')", ct);
                inserted = true;
                await db.Database.ExecuteSqlRawAsync("SET CONSTRAINTS ALL IMMEDIATE", ct);
                return 2;
            },
            async (context, violation, ct) =>
                violation.ConstraintName is "uq_deferred_slots_name"
                    ? await context
                        .Database.SqlQueryRaw<int>("SELECT owner AS \"Value\" FROM deferred_slots")
                        .SingleAsync(ct)
                    : null,
            AbortToken
        );

        inserted.Should().BeTrue("the insert defers the check");
        owner.Should().Be(1);
        db.Database.CurrentTransaction.Should().BeNull();
    }
}

public sealed class SqlServerRunOrConflictRaceTests(SqlServerUniqueConflictFixture fixture)
    : RunOrConflictRaceTests<SqlServerUniqueConflictFixture>(fixture),
        IClassFixture<SqlServerUniqueConflictFixture>;
