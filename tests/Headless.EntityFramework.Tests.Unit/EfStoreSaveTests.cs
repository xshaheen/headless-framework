// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A store save on a context whose application configured a retrying execution strategy, and the driver calls a
/// timed-out command transient, as Npgsql does.
/// </summary>
public sealed class EfStoreSaveTests : TestBase
{
    [Fact]
    public async Task should_send_a_save_that_ran_past_its_timeout_once()
    {
        // given
        await using var services = _CreateServices();
        var attempts = 0;

        // when
        var act = () =>
            services
                .GetRequiredService<IDbContextFactory<PlainDbContext>>()
                .SaveStoreChangesAsync(
                    (_, _) =>
                    {
                        attempts++;

                        throw new DbUpdateException("Save failed", new FakeDriverException(new TimeoutException()));
                    },
                    AbortToken
                );

        // then
        await act.Should().ThrowAsync<DbUpdateException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_repeat_another_transient_fault_on_a_fresh_context()
    {
        // given
        await using var services = _CreateServices();
        var contexts = new List<PlainDbContext>();

        // when
        var saved = await services
            .GetRequiredService<IDbContextFactory<PlainDbContext>>()
            .SaveStoreChangesAsync(
                (context, _) =>
                {
                    contexts.Add(context);

                    return contexts.Count == 1
                        ? throw new FakeDriverException(innerException: null)
                        : Task.FromResult(7);
                },
                AbortToken
            );

        // then
        saved.Should().Be(7);
        contexts.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_leave_the_retry_of_a_headless_context_to_its_own_save_pipeline()
    {
        // given: that pipeline repeats what is safe to repeat, and an outer retry would repeat what it held back
        await using var services = _CreateServices();
        var attempts = 0;

        // when
        var act = () =>
            services
                .GetRequiredService<IDbContextFactory<ManagedDbContext>>()
                .SaveStoreChangesAsync(
                    (_, _) =>
                    {
                        attempts++;

                        throw new FakeDriverException(innerException: null);
                    },
                    AbortToken
                );

        // then
        await act.Should().ThrowAsync<FakeDriverException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_send_the_save_of_a_headless_context_that_ran_past_its_timeout_once()
    {
        // given: rows with no events and no audit, which the save pipeline would write without its own transaction
        var interceptor = new CommandTimeoutInterceptor(timeout => new FakeDriverException(timeout), "INSERT");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await _CreateManagedServicesAsync(connection, interceptor);
        var factory = services.GetRequiredService<IDbContextFactory<ManagedDbContext>>();
        interceptor.Arm();

        // when
        var act = () => factory.SaveStoreChangesAsync(_AddRowAsync, AbortToken);

        // then
        (await act.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<TimeoutException>();
        interceptor.Commands.Should().Be(1);
        await using var context = await factory.CreateDbContextAsync(AbortToken);
        (await context.Set<Row>().CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_repeat_another_transient_fault_of_a_headless_context()
    {
        // given
        var interceptor = new CommandTimeoutInterceptor(_ => new FakeDriverException(innerException: null), "INSERT");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await _CreateManagedServicesAsync(connection, interceptor);
        var factory = services.GetRequiredService<IDbContextFactory<ManagedDbContext>>();
        interceptor.Arm();

        // when
        var saved = await factory.SaveStoreChangesAsync(_AddRowAsync, AbortToken);

        // then
        saved.Should().Be(1);
        interceptor.Commands.Should().Be(2);
        await using var context = await factory.CreateDbContextAsync(AbortToken);
        (await context.Set<Row>().CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_leave_the_applications_own_save_to_its_strategy_after_a_store_saved()
    {
        // given: a factory that hands the store the application's own scoped context, which outlives the store's save
        var interceptor = new CommandTimeoutInterceptor(timeout => new FakeDriverException(timeout), "INSERT");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await _CreateManagedServicesAsync(connection, interceptor);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ManagedDbContext>();
        await new SharedContextFactory(context).SaveStoreChangesAsync(_AddRowAsync, AbortToken);

        // when
        interceptor.Arm();
        var saved = await _AddRowAsync(context, AbortToken);

        // then
        saved.Should().Be(1);
        interceptor.Commands.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_repeat_a_transactional_write_whose_commit_failed(bool managed)
    {
        // given: a lost commit reply, which the driver calls transient although the write may have committed
        var commits = new CommitFaultInterceptor();
        await using var services = _CreateServices(commits);

        // when
        var writes = managed
            ? await _FailCommitAsync(services.GetRequiredService<IDbContextFactory<ManagedDbContext>>())
            : await _FailCommitAsync(services.GetRequiredService<IDbContextFactory<PlainDbContext>>());

        // then
        writes.Should().Be(1);
        commits.Commits.Should().Be(1);
    }

    [Fact]
    public async Task should_send_a_transactional_write_that_ran_past_its_timeout_once()
    {
        // given
        await using var services = _CreateServices();
        var attempts = 0;

        // when
        var act = () =>
            services
                .GetRequiredService<IDbContextFactory<PlainDbContext>>()
                .WriteInTransactionAsync(
                    (_, _) =>
                    {
                        attempts++;

                        throw new FakeDriverException(new TimeoutException());
                    },
                    AbortToken
                );

        // then
        await act.Should().ThrowAsync<FakeDriverException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_repeat_a_transactional_write_after_a_transient_fault_and_undo_the_failed_attempt()
    {
        // given
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await _CreateManagedServicesAsync(
            connection,
            new CommandTimeoutInterceptor(timeout => timeout)
        );
        var factory = services.GetRequiredService<IDbContextFactory<ManagedDbContext>>();
        var contexts = new List<ManagedDbContext>();

        // when
        await factory.WriteInTransactionAsync(
            async (context, ct) =>
            {
                contexts.Add(context);
                await _AddRowAsync(context, ct);

                if (contexts.Count == 1)
                {
                    throw new FakeDriverException(innerException: null);
                }
            },
            AbortToken
        );

        // then
        contexts.Should().HaveCount(2);
        await using var reader = await factory.CreateDbContextAsync(AbortToken);
        (await reader.Set<Row>().CountAsync(AbortToken)).Should().Be(1);
    }

    private async Task<int> _FailCommitAsync<TContext>(IDbContextFactory<TContext> factory)
        where TContext : DbContext
    {
        var writes = 0;
        var act = () =>
            factory.WriteInTransactionAsync(
                (_, _) =>
                {
                    writes++;

                    return Task.CompletedTask;
                },
                AbortToken
            );
        await act.Should().ThrowAsync<FakeDriverException>();

        return writes;
    }

    private static Task<int> _AddRowAsync(ManagedDbContext context, CancellationToken cancellationToken)
    {
        context.Add(new Row { Id = Guid.NewGuid() });

        return context.SaveChangesAsync(cancellationToken);
    }

    private async Task<ServiceProvider> _CreateManagedServicesAsync(
        SqliteConnection connection,
        CommandTimeoutInterceptor interceptor
    )
    {
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContextPool<ManagedDbContext>(options =>
            options
                .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(value => new RetryingStrategy(value)))
                .AddInterceptors(interceptor)
        );
        var provider = services.BuildServiceProvider();
        await using var context = await provider
            .GetRequiredService<IDbContextFactory<ManagedDbContext>>()
            .CreateDbContextAsync(AbortToken);
        await context.Database.EnsureCreatedAsync(AbortToken);

        return provider;
    }

    private static ServiceProvider _CreateServices(params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<PlainDbContext>(options => _UseRetryingSqlite(options, interceptors));
        services.AddHeadlessDbContext<ManagedDbContext>(options => _UseRetryingSqlite(options, interceptors));

        return services.BuildServiceProvider();
    }

    private static void _UseRetryingSqlite(DbContextOptionsBuilder options, IInterceptor[] interceptors)
    {
        options.UseSqlite("Data Source=:memory:", sqlite =>
            sqlite.ExecutionStrategy(dependencies => new RetryingStrategy(dependencies))
        );
        options.AddInterceptors(interceptors);
    }

    private sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options);

    private sealed class ManagedDbContext(DbContextOptions<ManagedDbContext> options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Row>();
        }
    }

    private sealed class SharedContextFactory(ManagedDbContext context) : IDbContextFactory<ManagedDbContext>
    {
        public ManagedDbContext CreateDbContext() => context;
    }

    private sealed class Row
    {
        public Guid Id { get; init; }
    }

    private sealed class CommitFaultInterceptor : DbTransactionInterceptor
    {
        public int Commits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Commits++;

            throw new FakeDriverException(innerException: null);
        }
    }

    private sealed class RetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is FakeDriverException;
    }

    private sealed class FakeDriverException(Exception? innerException)
        : DbException("The driver calls this fault transient.", innerException);
}
