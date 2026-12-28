// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A save through the Headless pipeline while a raw-connection inbox handles a message: one that would commit alone is
/// refused, and one that runs in a transaction, belongs to a built-in store, or bypasses the pipeline is not.
/// </summary>
public sealed class RawInboxSaveTests : TestBase
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task should_refuse_a_save_that_would_commit_alone(bool synchronous, bool hasChanges)
    {
        // given: an empty save is refused too, so the outcome does not depend on what the message changed
        await using var host = await Host.CreateAsync(AbortToken);
        await using var db = await host.CreateContextAsync(AbortToken);
        if (hasChanges)
        {
            db.Add(new Row { Id = Guid.CreateVersion7() });
        }

        // when
        var act = async () =>
        {
            using var attempt = RawInboxAttempt.Enter();
            await _SaveAsync(db, synchronous);
        };

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(RawInboxAttempt.RefusalMessage);
        (await host.CountRowsAsync(AbortToken)).Should().Be(0);

        // then: the refusal left the context as it was, so the same save works outside the attempt
        (await _SaveAsync(db, synchronous)).Should().Be(hasChanges ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_inside_a_transaction_the_context_carries(bool synchronous)
    {
        // given
        await using var host = await Host.CreateAsync(AbortToken);
        await using var db = await host.CreateContextAsync(AbortToken);
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        db.Add(new Row { Id = Guid.CreateVersion7() });

        // when
        using (RawInboxAttempt.Enter())
        {
            await _SaveAsync(db, synchronous);
        }

        // then
        await transaction.CommitAsync(AbortToken);
        (await host.CountRowsAsync(AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_a_sibling_inside_the_unit_another_context_began(bool synchronous)
    {
        // given: the sibling adopts the unit's transaction only when it saves
        await using var host = await Host.CreateAsync(AbortToken);
        await using var owner = await host.CreateContextAsync(AbortToken);
        await using var sibling = await host.CreateContextAsync(AbortToken);

        // when
        await host.UnitOfWorkFactory.RunAsync(
            owner,
            async (_, _) =>
            {
                using var attempt = RawInboxAttempt.Enter();
                sibling.Add(new Row { Id = Guid.CreateVersion7() });
                await _SaveAsync(sibling, synchronous);
            },
            AbortToken
        );

        // then
        (await host.CountRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_let_a_built_in_store_commit_alone_and_refuse_the_next_save()
    {
        // given
        await using var host = await Host.CreateAsync(AbortToken);
        await using var db = await host.CreateContextAsync(AbortToken);
        using var attempt = RawInboxAttempt.Enter();

        // when
        var stored = await host.ContextFactory.SaveStoreChangesAsync(
            (context, ct) =>
            {
                context.Add(new Row { Id = Guid.CreateVersion7() });

                return context.SaveChangesAsync(ct);
            },
            AbortToken
        );

        // then
        stored.Should().Be(1);
        (await host.CountRowsAsync(AbortToken)).Should().Be(1);
        var act = () => db.SaveChangesAsync(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(RawInboxAttempt.RefusalMessage);
    }

    [Fact]
    public async Task should_not_check_a_context_outside_the_headless_pipeline()
    {
        // given
        await using var host = await Host.CreateAsync(AbortToken);
        await using var db = new PlainDbContext(
            new DbContextOptionsBuilder<PlainDbContext>().UseSqlite(host.Connection).Options
        );
        db.Add(new Row { Id = Guid.CreateVersion7() });
        using var attempt = RawInboxAttempt.Enter();

        // when
        var saved = await db.SaveChangesAsync(AbortToken);

        // then
        saved.Should().Be(1);
    }

    private static Task<int> _SaveAsync(DbContext db, bool synchronous)
    {
#pragma warning disable CA1849 // The synchronous save path is the subject of the test.
        return synchronous ? Task.FromResult(db.SaveChanges()) : db.SaveChangesAsync(AbortToken);
#pragma warning restore CA1849
    }

    private sealed class Host(SqliteConnection connection, ServiceProvider services) : IAsyncDisposable
    {
        public SqliteConnection Connection => connection;

        public IDbContextFactory<ManagedDbContext> ContextFactory { get; } =
            services.GetRequiredService<IDbContextFactory<ManagedDbContext>>();

        public IUnitOfWorkFactory UnitOfWorkFactory { get; } = services.GetRequiredService<IUnitOfWorkFactory>();

        public static async Task<Host> CreateAsync(CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(cancellationToken);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessDbContextPool<ManagedDbContext>(options => options.UseSqlite(connection));
            var host = new Host(connection, services.BuildServiceProvider());
            await using var context = await host.CreateContextAsync(cancellationToken);
            await context.Database.EnsureCreatedAsync(cancellationToken);

            return host;
        }

        public Task<ManagedDbContext> CreateContextAsync(CancellationToken cancellationToken) =>
            ContextFactory.CreateDbContextAsync(cancellationToken);

        public async Task<int> CountRowsAsync(CancellationToken cancellationToken)
        {
            await using var context = await CreateContextAsync(cancellationToken);

            return await context.Set<Row>().CountAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class ManagedDbContext(DbContextOptions<ManagedDbContext> options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Row>();
        }
    }

    private sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row>();
        }
    }

    private sealed class Row
    {
        public Guid Id { get; init; }
    }
}
