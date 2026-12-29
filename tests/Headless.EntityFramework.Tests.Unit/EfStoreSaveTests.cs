// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Transactions;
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
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_save_a_change_to_one_row_when_another_connection_is_reading_the_sqlite_file(
        bool managed,
        bool retrying
    )
    {
        // given
        await using var file = new SqliteFileBeingRead();
        await using var services = _CreateServices(options =>
            options
                .UseSqlite(file.ConnectionString, sqlite =>
                {
                    if (retrying)
                    {
                        sqlite.ExecutionStrategy(dependencies => new RetryingStrategy(dependencies));
                    }
                })
                .AddInterceptors(file)
        );

        // when
        var rows = managed
            ? await _DeleteDuringReadAsync(services.GetRequiredService<IDbContextFactory<ManagedDbContext>>(), file)
            : await _DeleteDuringReadAsync(services.GetRequiredService<IDbContextFactory<PlainDbContext>>(), file);

        // then
        rows.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_a_change_to_one_row_inside_a_transaction_scope_when_another_connection_is_reading_the_sqlite_file(
        bool managed
    )
    {
        // given: EF Core refuses to use SQLite inside a TransactionScope, unless the application turns that off
        await using var file = new SqliteFileBeingRead();
        await using var services = _CreateServices(options =>
            options
                .UseSqlite(file.ConnectionString)
                .AddInterceptors(file)
                .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.AmbientTransactionWarning))
        );
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        // when
        var rows = managed
            ? await _DeleteDuringReadAsync(services.GetRequiredService<IDbContextFactory<ManagedDbContext>>(), file)
            : await _DeleteDuringReadAsync(services.GetRequiredService<IDbContextFactory<PlainDbContext>>(), file);

        // then
        rows.Should().Be(0);
    }

    [Fact]
    public async Task should_save_the_applications_own_context_in_a_transaction_only_while_a_store_saves()
    {
        // given: a factory that hands the store the application's own scoped context, which outlives the store's save
        var registrations = new ServiceCollection().AddLogging();
        registrations.AddHeadlessDbContextPool<ManagedDbContext>(options => options.UseSqlite("Data Source=:memory:"));
        await using var services = registrations.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ManagedDbContext>();
        AutoTransactionBehavior? whileSaving = null;

        // when
        await new SharedContextFactory(context).SaveStoreChangesAsync(
            (db, _) =>
            {
                whileSaving = db.Database.AutoTransactionBehavior;

                return Task.FromResult(0);
            },
            AbortToken
        );

        // then
        whileSaving.Should().Be(AutoTransactionBehavior.Always);
        context.Database.AutoTransactionBehavior.Should().Be(AutoTransactionBehavior.WhenNeeded);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_suppress_ambient_transaction_scope_during_transactional_write(bool retrying)
    {
        // given
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var services = _CreateServices(options => options.UseSqlite(connection, sqlite =>
            {
                if (retrying)
                {
                    sqlite.ExecutionStrategy(dependencies => new RetryingStrategy(dependencies));
                }
            }));
        var factory = services.GetRequiredService<IDbContextFactory<PlainDbContext>>();
        await using (var setup = await factory.CreateDbContextAsync(AbortToken))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        Transaction? observedInsideWrite = null;

        // when: caller opens a TransactionScope and lets it roll back without calling Complete()
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var outer = Transaction.Current;
            outer.Should().NotBeNull();

            await factory.WriteInTransactionAsync(
                async (context, ct) =>
                {
                    observedInsideWrite = Transaction.Current;
                    context.Add(new Row { Id = Guid.NewGuid() });
                    await context.SaveChangesAsync(ct);
                },
                AbortToken
            );

            Transaction.Current.Should().Be(outer);
        }

        // then
        observedInsideWrite.Should().BeNull();
        await using var reader = await factory.CreateDbContextAsync(AbortToken);
        (await reader.Set<Row>().CountAsync(AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_leave_disposed_ambient_transaction_after_thread_bound_scope_in_transactional_write(
        bool isCompleted
    )
    {
        await using var services = _CreateServices();
        var factory = services.GetRequiredService<IDbContextFactory<PlainDbContext>>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Run on a dedicated thread so a regression cannot poison a shared ThreadPool thread for other tests.
        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                var ranOutside = false;
                Task call;

                using (var outer = new TransactionScope())
                {
                    var callers = Transaction.Current;

                    if (isCompleted)
                    {
                        outer.Complete();
                    }

                    call = factory.WriteInTransactionAsync(
                        async (_, _) =>
                        {
                            ranOutside = Transaction.Current is null;
                            started.SetResult();
                            await release.Task.ConfigureAwait(false);
                        },
                        AbortToken
                    );

                    if (!isCompleted)
                    {
                        Transaction.Current.Should().Be(callers);
                    }
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult();
                ranOutside.Should().BeTrue();
                Transaction.Current.Should().BeNull();

                // Constructing a new scope on the same thread must not observe the disposed outer transaction.
                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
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

    /// <summary>Deletes the only row while the file is read, and returns how many rows are left.</summary>
    private static async Task<int> _DeleteDuringReadAsync<TContext>(
        IDbContextFactory<TContext> factory,
        SqliteFileBeingRead file
    )
        where TContext : DbContext
    {
        var row = new Row { Id = Guid.NewGuid() };
        await using var context = await factory.CreateDbContextAsync(AbortToken);
        await context.Database.EnsureCreatedAsync(AbortToken);
        context.Add(row);
        await context.SaveChangesAsync(AbortToken);
        await file.StartReadAsync(AbortToken);

        await factory.SaveStoreChangesAsync(
            (db, ct) =>
            {
                db.Remove(row);

                return db.SaveChangesAsync(ct);
            },
            AbortToken
        );

        return await context.Set<Row>().CountAsync(AbortToken);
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
        return _CreateServices(options =>
            options
                .UseSqlite("Data Source=:memory:", sqlite =>
                    sqlite.ExecutionStrategy(dependencies => new RetryingStrategy(dependencies))
                )
                .AddInterceptors(interceptors)
        );
    }

    private static ServiceProvider _CreateServices(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<PlainDbContext>(configure);
        services.AddHeadlessDbContext<ManagedDbContext>(configure);

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_leave_a_disposed_ambient_transaction_after_a_callers_thread_bound_scope_ends(
        bool isCompleted
    )
    {
        await using var services = _CreateServices();
        var factory = services.GetRequiredService<IDbContextFactory<PlainDbContext>>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Run on a dedicated thread so a regression cannot poison a shared ThreadPool thread for other tests.
        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                var ranOutside = false;
                Task<int> call;

                using (var outer = new TransactionScope())
                {
                    var callers = Transaction.Current;

                    if (isCompleted)
                    {
                        outer.Complete();
                    }

                    call = factory.SaveStoreChangesAsync(
                        async (_, _) =>
                        {
                            ranOutside = Transaction.Current is null;
                            started.SetResult();
                            await release.Task.ConfigureAwait(false);

                            return 1;
                        },
                        AbortToken
                    );

                    if (!isCompleted)
                    {
                        Transaction.Current.Should().Be(callers);
                    }
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult().Should().Be(1);
                ranOutside.Should().BeTrue();
                Transaction.Current.Should().BeNull();

                // Constructing a new scope on the same thread must not observe the disposed outer transaction.
                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    private sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Row>();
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
