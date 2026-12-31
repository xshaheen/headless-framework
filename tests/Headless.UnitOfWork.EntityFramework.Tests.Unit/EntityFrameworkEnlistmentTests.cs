// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

#pragma warning disable CA2025 // False positive: each assertion awaits the enlisted call before the unit it captured is disposed.

/// <summary>
/// A store's context from its own factory runs one call on a caller's unit-of-work transaction, then gets its own
/// connection back. Each test uses its own database file under the test output, because an open in-memory SQLite
/// connection reports no data source to compare.
/// </summary>
public sealed class EntityFrameworkEnlistmentTests : TestBase
{
    private readonly string _databasePath = Path.Combine(AppContext.BaseDirectory, $"enlist-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;

    private readonly ServiceProvider _services;
    private readonly SqliteConnection _unitConnection;

    public EntityFrameworkEnlistmentTests()
    {
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        _services = services.BuildServiceProvider();
        _connectionString = $"Data Source={_databasePath};Pooling=False";
        _unitConnection = new SqliteConnection(_connectionString);
    }

    private IUnitOfWorkFactory Factory => _services.GetRequiredService<IUnitOfWorkFactory>();

    [Fact]
    public async Task should_write_inside_the_unit_and_roll_back_with_it()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _PooledFactory(options => options.UseSqlite(_connectionString));

        // when
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            var seen = await EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe write",
                async (db, ct) =>
                {
                    db.Probes.Add(new ProbeRow { Name = "enlisted" });
                    await db.SaveChangesAsync(ct);

                    return await db.Probes.CountAsync(ct);
                },
                AbortToken
            );

            seen.Should().Be(1);
            await unit.RollbackAsync();
        }

        // then
        (await _CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_commit_with_the_unit_and_give_the_pooled_context_its_connection_back()
    {
        // given one pooled instance, so the next lease is the context that borrowed the unit's connection
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _PooledFactory(options => options.UseSqlite(_connectionString));

        // when
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe write",
                (db, ct) =>
                {
                    db.Probes.Add(new ProbeRow { Name = "enlisted" });

                    return db.SaveChangesAsync(ct);
                },
                AbortToken
            );

            await unit.CompleteAsync(AbortToken);
        }

        // then
        await using var next = await storeFactory.CreateDbContextAsync(AbortToken);
        next.Database.GetDbConnection().Should().NotBeSameAs(_unitConnection);
        next.Database.GetConnectionString().Should().Be(_connectionString);
        next.Database.CurrentTransaction.Should().BeNull();
        (await next.Probes.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_restore_a_connection_the_context_options_supply()
    {
        // given a store context configured with its own connection it does not own
        await using var owner = await _CreateOwnerAsync();
        await using var supplied = new SqliteConnection(_connectionString);
        var storeFactory = _PooledFactory(options => options.UseSqlite(supplied));

        // when
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe read",
                (db, ct) => db.Probes.CountAsync(ct),
                AbortToken
            );
        }

        // then
        await using var next = await storeFactory.CreateDbContextAsync(AbortToken);
        next.Database.GetDbConnection().Should().BeSameAs(supplied);
    }

    [Fact]
    public async Task should_refuse_a_context_that_owns_the_connection_its_options_supply()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        await using var supplied = new SqliteConnection(_connectionString);
        var storeFactory = _PooledFactory(options => options.UseSqlite(supplied, contextOwnsConnection: true));
        await using var unit = await Factory.BeginAsync(owner, AbortToken);

        // when
        var act = () =>
            EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe read",
                (db, ct) => db.Probes.CountAsync(ct),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*contextOwnsConnection: false*");
        unit.State.Should().Be(UnitOfWorkState.Active);
    }

    [Fact]
    public async Task should_join_a_unit_a_retrying_context_did_not_begin()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _RetryingFactory();

        // when
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe write",
                (db, ct) =>
                {
                    db.Probes.Add(new ProbeRow { Name = "enlisted" });

                    return db.SaveChangesAsync(ct);
                },
                AbortToken
            );
            await unit.CompleteAsync(AbortToken);
        }

        // then
        (await _CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_surface_a_transient_fault_to_the_units_owner_instead_of_retrying_it()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _RetryingFactory();
        await using var unit = await Factory.BeginAsync(owner, AbortToken);
        var attempts = 0;

        // when
        var act = () =>
            EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe write",
                (db, ct) =>
                    db
                        .Database.CreateExecutionStrategy()
                        .ExecuteAsync<int>(
                            _ =>
                            {
                                attempts++;

                                throw new TransientMarkerException();
                            },
                            ct
                        ),
                AbortToken
            );

        // then - the strategy would run it twice on its own, and it is free to retry again after the call
        await act.Should().ThrowAsync<TransientMarkerException>();
        attempts.Should().Be(1);
        ExecutionStrategy.Current.Should().BeNull();
    }

    [Fact]
    public async Task should_give_the_pooled_context_its_connection_back_when_the_work_is_cancelled()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _PooledFactory(options => options.UseSqlite(_connectionString));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when - the call is cancelled after it wrote its row
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            var act = () =>
                EntityFrameworkEnlistment.RunAsync(
                    storeFactory,
                    unit,
                    "the probe store",
                    "probe write",
                    async (db, ct) =>
                    {
                        db.Probes.Add(new ProbeRow { Name = "enlisted" });
                        await db.SaveChangesAsync(ct);
                        await cancellation.CancelAsync();

                        return await db.Probes.CountAsync(ct);
                    },
                    cancellation.Token
                );

            await act.Should().ThrowAsync<OperationCanceledException>();
            await unit.RollbackAsync();
        }

        // then
        await using var next = await storeFactory.CreateDbContextAsync(AbortToken);
        next.Database.GetDbConnection().Should().NotBeSameAs(_unitConnection);
        next.Database.GetConnectionString().Should().Be(_connectionString);
        next.Database.CurrentTransaction.Should().BeNull();
        (await next.Probes.CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_a_unit_on_another_database()
    {
        // given
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _PooledFactory(options =>
            options.UseSqlite(
                $"Data Source={Path.Combine(AppContext.BaseDirectory, $"other-{Guid.NewGuid():N}.db")};Pooling=False"
            )
        );
        await using var unit = await Factory.BeginAsync(owner, AbortToken);

        // when
        var act = () =>
            EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe read",
                (db, ct) => db.Probes.CountAsync(ct),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*the probe store is configured for*");
    }

    [Fact]
    public async Task should_refuse_a_unit_without_a_relational_resource()
    {
        // given
        var storeFactory = _PooledFactory(options => options.UseSqlite(_connectionString));
        await using var unit = await Factory.BeginAsync(AbortToken);

        // when
        var act = () =>
            EntityFrameworkEnlistment.RunAsync(
                storeFactory,
                unit,
                "the probe store",
                "probe read",
                (db, ct) => db.Probes.CountAsync(ct),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no relational resource*");
    }

    [Fact]
    public async Task should_unregister_pooled_sibling_context_so_a_later_pool_lease_does_not_block_owner_replay()
    {
        // given — pool size 1 so Request B leases the exact DbContext instance Request A returned after enlistment
        await using var owner = await _CreateOwnerAsync();
        var storeFactory = _PooledFactory(options => options.UseSqlite(_connectionString));
        var attempts = 0;
        ProbeDbContext? leasedByOtherRequest = null;

        try
        {
            await Factory.RunAsync(
                owner,
                async (unit, ct) =>
                {
                    attempts++;

                    if (leasedByOtherRequest is not null)
                    {
                        await leasedByOtherRequest.DisposeAsync();
                        leasedByOtherRequest = null;
                    }

                    await EntityFrameworkEnlistment.RunAsync(
                        storeFactory,
                        unit,
                        "the probe store",
                        "probe write",
                        async (db, innerCt) =>
                        {
                            db.UnitOfWork().Should().BeSameAs(unit);
                            db.Probes.Add(new ProbeRow { Name = $"attempt-{attempts}" });
                            await db.SaveChangesAsync(innerCt);
                            return 1;
                        },
                        ct
                    );

                    if (attempts == 1)
                    {
                        // Another request concurrently holds the pooled instance and tracks an entity while Request A
                        // hits a retryable fault and its replay guard checks SharedConnectionContexts.
                        leasedByOtherRequest = await storeFactory.CreateDbContextAsync(ct);
                        leasedByOtherRequest.Probes.Add(new ProbeRow { Name = "other-request" });

                        throw new DbUpdateConcurrencyException("Simulated retryable conflict.");
                    }
                },
                System.Data.IsolationLevel.ReadCommitted,
                EntityFrameworkConflictRetry.Create(),
                AbortToken
            );
        }
        finally
        {
            if (leasedByOtherRequest is not null)
            {
                await leasedByOtherRequest.DisposeAsync();
            }
        }

        attempts.Should().Be(2, "the returned pooled sibling must no longer be tracked by the owner's unit");
        (await _CountAsync()).Should().Be(1);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await _unitConnection.DisposeAsync();
        File.Delete(_databasePath);
        await base.DisposeAsyncCore();
    }

    /// <summary>The unit's owner: a context over the open connection that keeps the shared database alive.</summary>
    private async Task<ProbeDbContext> _CreateOwnerAsync()
    {
        await _unitConnection.OpenAsync(AbortToken);
        var owner = new ProbeDbContext(
            new DbContextOptionsBuilder<ProbeDbContext>().UseSqlite(_unitConnection).Options
        );
        await owner.Database.EnsureCreatedAsync(AbortToken);

        return owner;
    }

    private static PooledDbContextFactory<ProbeDbContext> _PooledFactory(
        Action<DbContextOptionsBuilder<ProbeDbContext>> configure
    )
    {
        var builder = new DbContextOptionsBuilder<ProbeDbContext>();
        configure(builder);

        return new PooledDbContextFactory<ProbeDbContext>(builder.Options, poolSize: 1);
    }

    private PooledDbContextFactory<ProbeDbContext> _RetryingFactory() =>
        _PooledFactory(options =>
            options
                .UseSqlite(_connectionString)
                .ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );

    private async Task<int> _CountAsync()
    {
        await using var db = new ProbeDbContext(
            new DbContextOptionsBuilder<ProbeDbContext>().UseSqlite(_connectionString).Options
        );

        return await db.Probes.CountAsync(AbortToken);
    }
}
#pragma warning restore CA2025
