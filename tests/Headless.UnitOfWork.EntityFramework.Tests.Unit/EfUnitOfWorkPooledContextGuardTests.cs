// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Proves that a pooled <see cref="DbContext" /> lease rollover neutralizes any leaked <see cref="IUnitOfWork" />
/// handle from an earlier lease so late disposal, rollback, or completion cannot touch the active lease's transaction.
/// </summary>
public sealed class EfUnitOfWorkPooledContextGuardTests : TestBase
{
    [Fact]
    public async Task should_refuse_completion_and_skip_rollback_or_dispose_after_pooled_context_lease_rollover()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        services.AddDbContextPool<ProbeDbContext>(options => options.UseSqlite(connection));

        await using var root = services.BuildServiceProvider();
        await using (var initScope = root.CreateAsyncScope())
        {
            await initScope
                .ServiceProvider.GetRequiredService<ProbeDbContext>()
                .Database.EnsureCreatedAsync(AbortToken);
        }

        ProbeDbContext db1;
        DbContextId lease1Id;
        IUnitOfWork leakedUnit;
        SpyDbContextTransaction spyTransaction;
        EfUnitOfWorkResource spyResource;

        // Lease 1: begin an owned unit and leak the handle past scope disposal.
        var scope1 = root.CreateAsyncScope();
        var factory = scope1.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        db1 = scope1.ServiceProvider.GetRequiredService<ProbeDbContext>();
        lease1Id = db1.ContextId;
        leakedUnit = await factory.BeginAsync(db1, AbortToken);

        // Also capture an EfUnitOfWorkResource over a spy transaction on lease 1 to assert zero driver calls after rollover.
        var realTx1 = db1.Database.CurrentTransaction!;
        spyTransaction = new SpyDbContextTransaction(realTx1);
        spyResource = new EfUnitOfWorkResource(db1, spyTransaction, owned: true);

        // Return db1 to the pool without disposing leakedUnit (plain AddDbContextPool<T> performs no manual Unbind).
        await scope1.DisposeAsync();

        // Lease 2: re-acquire the exact same pooled DbContext instance under a new ContextId lease.
        await using var scope2 = root.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ProbeDbContext>();
        ReferenceEquals(db2, db1).Should().BeTrue("AddDbContextPool should hand back the same DbContext instance");
        db2.ContextId.Should().NotBe(lease1Id, "each pool checkout must receive a distinct ContextId lease");

        await factory.RunAsync(
            db2,
            async (unit2, ct) =>
            {
                db2.Probes.Add(new ProbeRow { Name = "lease-2-committed" });
                await db2.SaveChangesAsync(ct);

                // Spy resource from lease 1 must report completed and never touch commit, rollback, or dispose.
                spyResource.IsTransactionCompleted.Should().BeTrue();
                await spyResource.RollbackAsync(ct);
                await spyResource.ReleaseAfterCommitAsync();
                spyTransaction.RollbackCalls.Should().Be(0);
                spyTransaction.DisposeCalls.Should().Be(0);

                var spyPrepare = () => spyResource.PrepareCommitAsync(ct).AsTask();
                await spyPrepare.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease*");

                var spyCommit = () => spyResource.CommitAsync(ct).AsTask();
                await spyCommit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease*");
                spyTransaction.CommitCalls.Should().Be(0);

                // Leaked unit from lease 1 was already abandoned when lease 2 probed the shared connection binding,
                // so completing it throws ObjectDisposedException and late disposal leaves lease 2 intact.
                var leakedComplete = () => leakedUnit.CompleteAsync(ct).AsTask();
                await leakedComplete.Should().ThrowAsync<ObjectDisposedException>();
                await leakedUnit.DisposeAsync();

                db2.Database.CurrentTransaction.Should().NotBeNull();
                unit2.State.Should().Be(UnitOfWorkState.Active);
            },
            AbortToken
        );

        await using var verifyScope = root.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        (await verifyDb.Probes.AsNoTracking().Select(x => x.Name).ToListAsync(AbortToken))
            .Should()
            .Equal("lease-2-committed");
    }

    [Fact]
    public async Task should_refuse_completion_with_lease_error_when_unbound_leaked_unit_survives_into_next_pool_lease()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"headless-uow-pool-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddUnitOfWork();
            services.AddEntityFrameworkUnitOfWork();
            services.AddDbContextPool<ProbeDbContext>(options => options.UseSqlite(connectionString));

            await using var root = services.BuildServiceProvider();
            await using (var initScope = root.CreateAsyncScope())
            {
                await initScope
                    .ServiceProvider.GetRequiredService<ProbeDbContext>()
                    .Database.EnsureCreatedAsync(AbortToken);
            }

            ProbeDbContext db1;
            DbContextId lease1Id;
            IUnitOfWork leakedUnit;

            var scope1 = root.CreateAsyncScope();
            var factory = scope1.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
            db1 = scope1.ServiceProvider.GetRequiredService<ProbeDbContext>();
            lease1Id = db1.ContextId;
            leakedUnit = await factory.BeginAsync(db1, AbortToken);

            // Configured with a connection string (EF owns the connection), so Unbind removes both context and
            // connection bindings — matching HeadlessDbContext disposal on scope end — leaving leakedUnit undisposed.
            DbContextUnitOfWorkBinding.Unbind(db1);
            await scope1.DisposeAsync();

            await using var scope2 = root.CreateAsyncScope();
            var db2 = scope2.ServiceProvider.GetRequiredService<ProbeDbContext>();
            ReferenceEquals(db2, db1).Should().BeTrue();
            db2.ContextId.Should().NotBe(lease1Id);

            await factory.RunAsync(
                db2,
                async (unit2, ct) =>
                {
                    db2.Probes.Add(new ProbeRow { Name = "lease-2-file-committed" });
                    await db2.SaveChangesAsync(ct);

                    var leakedComplete = () => leakedUnit.CompleteAsync(ct).AsTask();
                    await leakedComplete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease*");
                    await leakedUnit.DisposeAsync();

                    db2.Database.CurrentTransaction.Should().NotBeNull();
                    unit2.State.Should().Be(UnitOfWorkState.Active);
                },
                AbortToken
            );

            await using var verifyScope = root.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            (await verifyDb.Probes.AsNoTracking().Select(x => x.Name).ToListAsync(AbortToken))
                .Should()
                .Equal("lease-2-file-committed");
        }
        finally
        {
            SqliteConnection.ClearAllPools();

            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task should_evict_leaked_observed_enlist_unit_on_plain_pooled_dbcontext_without_poisoning_next_lease()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        services.AddDbContextPool<ProbeDbContext>(options => options.UseSqlite(connection));

        await using var root = services.BuildServiceProvider();
        await using (var initScope = root.CreateAsyncScope())
        {
            await initScope
                .ServiceProvider.GetRequiredService<ProbeDbContext>()
                .Database.EnsureCreatedAsync(AbortToken);
        }

        ProbeDbContext db1;
        DbContextId lease1Id;
        IUnitOfWork leakedObservedUnit;

        // Plain AddDbContextPool<T> (no HeadlessDbContextRuntime.Release / manual Unbind):
        // Request 1 enlists an observed unit and leaks the handle past scope disposal.
        var scope1 = root.CreateAsyncScope();
        var factory = scope1.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        db1 = scope1.ServiceProvider.GetRequiredService<ProbeDbContext>();
        lease1Id = db1.ContextId;
        var tx1 = await db1.Database.BeginTransactionAsync(AbortToken);
        leakedObservedUnit = factory.Enlist(db1, tx1);
        await tx1.CommitAsync(AbortToken);
        await tx1.DisposeAsync();
        await scope1.DisposeAsync();

        // Request 2 leases the same pooled DbContext instance and must NOT be poisoned by leakedObservedUnit.
        await using var scope2 = root.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ProbeDbContext>();
        ReferenceEquals(db2, db1).Should().BeTrue();
        db2.ContextId.Should().NotBe(lease1Id);

        await factory.RunAsync(
            db2,
            async (unit2, ct) =>
            {
                db2.Probes.Add(new ProbeRow { Name = "lease-2-after-leaked-enlist" });
                await db2.SaveChangesAsync(ct);
                unit2.State.Should().Be(UnitOfWorkState.Active);
            },
            AbortToken
        );

        await leakedObservedUnit.DisposeAsync();

        await using var verifyScope = root.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        (await verifyDb.Probes.AsNoTracking().Select(x => x.Name).ToListAsync(AbortToken))
            .Should()
            .Equal("lease-2-after-leaked-enlist");
    }

    [Fact]
    public async Task should_treat_disposed_and_idle_in_pool_dbcontext_as_superseded_without_throwing_object_disposed()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        services.AddDbContextPool<ProbeDbContext>(options => options.UseSqlite(connection));

        await using var root = services.BuildServiceProvider();
        await using (var initScope = root.CreateAsyncScope())
        {
            await initScope
                .ServiceProvider.GetRequiredService<ProbeDbContext>()
                .Database.EnsureCreatedAsync(AbortToken);
        }

        // 1. Pooled DbContext sitting idle in pool after scope1 disposal (before any lease 2 checkout).
        var scope1 = root.CreateAsyncScope();
        var factory = scope1.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var db1 = scope1.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var tx1 = await db1.Database.BeginTransactionAsync(AbortToken);
        var observedUnit = factory.Enlist(db1, tx1);
        var observedFailedDrained = false;
        observedUnit.OnFailed(_ =>
        {
            observedFailedDrained = true;
            return ValueTask.CompletedTask;
        });
        await scope1.DisposeAsync();

        ((IRelationalUnitOfWorkResource)observedUnit.Resource!)
            .IsTransactionCompleted.Should()
            .BeTrue("an idle-in-pool DbContext must report completed without throwing ObjectDisposedException");
        await observedUnit.DisposeAsync();
        observedFailedDrained.Should().BeTrue("disposing an observed unit on a disposed context must drain OnFailed");

        // 2. Owned unit over an idle-in-pool DbContext must refuse CompleteAsync with a lease error and dispose cleanly.
        var scope2 = root.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var ownedUnit = await factory.BeginAsync(db2, AbortToken);
        var ownedFailedDrained = false;
        ownedUnit.OnFailed(_ =>
        {
            ownedFailedDrained = true;
            return ValueTask.CompletedTask;
        });
        await scope2.DisposeAsync();

        var idleComplete = () => ownedUnit.CompleteAsync(AbortToken).AsTask();
        await idleComplete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease*");
        ownedFailedDrained.Should().BeTrue();
        await ownedUnit.DisposeAsync();

        // 3. Non-pooled disposed DbContext must behave the same way.
        await using var nonPooledDb = new ProbeDbContext(
            new DbContextOptionsBuilder<ProbeDbContext>().UseSqlite(connection).Options
        );
        var nonPooledUnit = await factory.BeginAsync(nonPooledDb, AbortToken);
        await nonPooledDb.DisposeAsync();

        ((IRelationalUnitOfWorkResource)nonPooledUnit.Resource!).IsTransactionCompleted.Should().BeTrue();
        var disposedComplete = () => nonPooledUnit.CompleteAsync(AbortToken).AsTask();
        await disposedComplete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease*");
        await nonPooledUnit.DisposeAsync();
    }

    [Fact]
    public async Task should_ignore_re_leased_pooled_sibling_context_in_shared_connection_contexts_replay_check_and_dispose()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        await using var ownerDb = new ProbeDbContext(
            new DbContextOptionsBuilder<ProbeDbContext>().UseSqlite(connection).Options
        );
        await ownerDb.Database.EnsureCreatedAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        services.AddDbContextPool<ProbeDbContext>(options => options.UseSqlite(connection));

        await using var root = services.BuildServiceProvider();
        var factory = root.GetRequiredService<IUnitOfWorkFactory>();

        // Owner begins a unit on the shared connection.
        await using var ownerUnit = await factory.BeginAsync(ownerDb, AbortToken);

        ProbeDbContext siblingLease1;
        DbContextId lease1Id;

        // Plain pooled sibling joins the owner's unit on lease 1, tracks nothing, then returns to the pool without Unbind.
        await using (var scope1 = root.CreateAsyncScope())
        {
            siblingLease1 = scope1.ServiceProvider.GetRequiredService<ProbeDbContext>();
            lease1Id = siblingLease1.ContextId;
            siblingLease1.UnitOfWork().Should().BeSameAs(ownerUnit);
            siblingLease1.Database.CurrentTransaction.Should().NotBeNull();
        }

        // Another request leases the exact same pooled DbContext instance under a new ContextId and tracks an entity.
        await using var scope2 = root.CreateAsyncScope();
        var siblingLease2 = scope2.ServiceProvider.GetRequiredService<ProbeDbContext>();
        ReferenceEquals(siblingLease2, siblingLease1).Should().BeTrue();
        siblingLease2.ContextId.Should().NotBe(lease1Id);
        siblingLease2.Probes.Add(new ProbeRow { Name = "other-request-lease-2" });

        // Replay check on ownerUnit must ignore siblingLease2 because its ContextId lease has rolled over.
        DbContextUnitOfWorkBinding
            .HasSiblingContextWithTrackedEntities(ownerUnit)
            .Should()
            .BeFalse("a re-leased pooled sibling context belongs to another request and must not be inspected");

        // Disposing ownerUnit (which disposes SharedConnectionContexts) must also skip siblingLease2 cleanly.
        await ownerUnit.RollbackAsync();
        siblingLease2.ChangeTracker.Entries().Should().ContainSingle();
    }

    private sealed class SpyDbContextTransaction(IDbContextTransaction inner)
        : IDbContextTransaction,
            IInfrastructure<DbTransaction>
    {
        public int CommitCalls { get; private set; }
        public int RollbackCalls { get; private set; }
        public int DisposeCalls { get; private set; }

        public Guid TransactionId => inner.TransactionId;

        public DbTransaction Instance => inner.GetDbTransaction();

        public void Commit() => CommitCalls++;

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCalls++;
            return Task.CompletedTask;
        }

        public void Rollback() => RollbackCalls++;

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCalls++;
            return Task.CompletedTask;
        }

        public void Dispose() => DisposeCalls++;

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
