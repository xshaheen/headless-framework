// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// What a <c>RunAsync(db, …)</c> block that did not commit leaves on its context: nothing tracked, so the caller's next
/// save cannot store what the block rolled back. A joined block never touches what its owner tracks, and a caller that
/// commits its own transaction reads the rollback-only mark first.
/// </summary>
public abstract class EntityFrameworkReturnedErrorConformanceTests(
    IUnitOfWorkRunFixture probes,
    Action<DbContextOptionsBuilder> useProvider
) : TestBase
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The block refused.");

    [Fact]
    public virtual async Task should_store_only_the_new_row_when_the_context_saves_after_a_refused_block()
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);

        var refused = await factory.RunAsync<Result>(
            db,
            async (_, ct) =>
            {
                db.Probes.Add(new ReplayProbeRow { Name = "saved-then-refused" });
                await db.SaveChangesAsync(ct);
                db.Probes.Add(new ReplayProbeRow { Name = "never-saved" });

                return _Refused;
            },
            AbortToken
        );

        refused.IsSuccess.Should().BeFalse();
        db.ChangeTracker.Entries().Should().BeEmpty();
        db.Probes.Add(new ReplayProbeRow { Name = "after" });
        await db.SaveChangesAsync(AbortToken);
        (await _ReadNamesAsync(db)).Should().Equal("after");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(IsolationLevel.Serializable)]
    public virtual async Task should_commit_or_roll_back_a_block_that_takes_no_unit(IsolationLevel? isolation)
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);

        Func<CancellationToken, Task> save = async ct =>
        {
            db.UnitOfWork().Should().NotBeNull();
            db.Probes.Add(new ReplayProbeRow { Name = "saved" });
            await db.SaveChangesAsync(ct);
        };
        Func<CancellationToken, Task<Result>> refuse = async ct =>
        {
            db.Probes.Add(new ReplayProbeRow { Name = "refused" });
            await db.SaveChangesAsync(ct);

            return _Refused;
        };

        await (
            isolation is { } level
                ? factory.RunAsync(db, save, level, AbortToken)
                : factory.RunAsync(db, save, AbortToken)
        );
        db.ChangeTracker.Clear();
        var refused = await (
            isolation is { } same
                ? factory.RunAsync(db, refuse, same, AbortToken)
                : factory.RunAsync(db, refuse, AbortToken)
        );

        refused.IsSuccess.Should().BeFalse();
        (await _ReadNamesAsync(db)).Should().Equal("saved");
    }

    [Fact]
    public virtual async Task should_start_a_second_block_when_the_first_one_was_refused()
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);

        _ = await factory.RunAsync<Result>(
            db,
            (_, _) =>
            {
                db.Probes.Add(new ReplayProbeRow { Name = "refused" });

                return Task.FromResult<Result>(_Refused);
            },
            AbortToken
        );
#pragma warning disable HF2006 // The first block is always refused, and the test proves that the refusal leaves the context empty.
        await factory.RunAsync(
            db,
            async (_, ct) =>
            {
                db.Probes.Add(new ReplayProbeRow { Name = "second" });
                await db.SaveChangesAsync(ct);
            },
            AbortToken
        );
#pragma warning restore HF2006

        (await _ReadNamesAsync(db)).Should().Equal("second");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_leave_the_context_empty_when_the_block_throws_or_rolls_back_itself(bool throws)
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);

        InvalidDataException? fault = null;

        // Awaited in place rather than through a deferred delegate, so the session outlives the block.
        try
        {
            await factory.RunAsync(
                db,
                async (unit, ct) =>
                {
                    db.Probes.Add(new ReplayProbeRow { Name = "discarded" });
                    await db.SaveChangesAsync(ct);

                    if (throws)
                    {
                        throw new InvalidDataException("The block failed.");
                    }

                    await unit.RollbackAsync();
                },
                AbortToken
            );
        }
        catch (InvalidDataException e)
        {
            fault = e;
        }

        (fault is not null).Should().Be(throws);
        db.ChangeTracker.Entries().Should().BeEmpty();
        (await _ReadNamesAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_keep_the_entities_tracked_when_the_block_commits()
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);
        var row = new ReplayProbeRow { Name = "committed" };

        var result = await factory.RunAsync<Result>(
            db,
            async (_, ct) =>
            {
                db.Probes.Add(row);
                await db.SaveChangesAsync(ct);

                return Result.Success;
            },
            AbortToken
        );

        result.IsSuccess.Should().BeTrue();
        db.Entry(row).State.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public virtual async Task should_leave_the_owners_entities_tracked_until_the_owner_ends_when_a_joined_block_fails()
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);
        var trackedAfterJoin = 0;

        UnitOfWorkRollbackOnlyException? thrown = null;

        try
        {
            await factory.RunAsync(
                db,
                async (owner, ct) =>
                {
                    db.Probes.Add(new ReplayProbeRow { Name = "owner" });
                    _ = await factory.RunAsync<Result>(db, (_, _) => Task.FromResult<Result>(_Refused), ct);
                    trackedAfterJoin = db.ChangeTracker.Entries().Count();
                },
                AbortToken
            );
        }
        catch (UnitOfWorkRollbackOnlyException e)
        {
            thrown = e;
        }

        thrown.Should().NotBeNull();
        thrown.Error.Should().BeSameAs(_Refused);
        trackedAfterJoin.Should().Be(1);
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_let_the_caller_read_the_mark_before_it_commits_its_own_transaction()
    {
        await using var session = await _StartAsync();
        var (factory, db) = (session.Factory, session.Db);
        var failures = new List<UnitOfWorkFailure>();

        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await using var unit = factory.Enlist(db, transaction);
            unit.OnFailed(failure =>
            {
                failures.Add(failure);

                return ValueTask.CompletedTask;
            });

            var joined = await factory.RunAsync<Result>(
                db,
                async (_, ct) =>
                {
                    db.Probes.Add(new ReplayProbeRow { Name = "refused" });
                    await db.SaveChangesAsync(ct);

                    return _Refused;
                },
                AbortToken
            );

            joined.IsSuccess.Should().BeFalse();
            unit.State.Should().Be(UnitOfWorkState.Active, "the transaction still belongs to the caller");
            unit.RollbackOnlyError.Should().BeSameAs(_Refused);
            await transaction.RollbackAsync(AbortToken);

            var complete = () => unit.CompleteAsync(AbortToken).AsTask();
            (await complete.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>())
                .Which.Error.Should()
                .BeSameAs(_Refused);
        }

        failures.Should().ContainSingle().Which.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    private async Task<Session> _StartAsync()
    {
        await probes.ResetAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEntityFrameworkUnitOfWork();
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var builder = new DbContextOptionsBuilder<ReplayProbeDbContext>();
        useProvider(builder);

        return new Session(provider, new ReplayProbeDbContext(builder.Options));
    }

    private Task<List<string?>> _ReadNamesAsync(ReplayProbeDbContext db)
    {
        return db.Probes.AsNoTracking().OrderBy(row => row.Id).Select(row => row.Name).ToListAsync(AbortToken);
    }

    private sealed class Session(ServiceProvider provider, ReplayProbeDbContext db) : IAsyncDisposable
    {
        public IUnitOfWorkFactory Factory { get; } = provider.GetRequiredService<IUnitOfWorkFactory>();

        public ReplayProbeDbContext Db => db;

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await provider.DisposeAsync();
        }
    }
}
