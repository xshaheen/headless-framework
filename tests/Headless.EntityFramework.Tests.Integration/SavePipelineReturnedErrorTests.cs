// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// Proves on each engine that a save commits nothing when a domain-event handler ran a block that joined the save's unit
/// and returned an error: the save pipeline owns that commit, so it checks the unit's mark itself.
/// </summary>
public abstract class SavePipelineReturnedErrorTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : ISavePipelineReturnedErrorFixture
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The handler's command refused.");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_store_nothing_and_throw_the_joined_error_when_the_save_owns_the_transaction(bool sync)
    {
        await using var connection = fixture.CreateConnection();
        await using var provider = await _CreateProviderAsync(connection);
        var evidence = provider.GetRequiredService<HandlerEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RefusedSaveDbContext>();
        db.Rows.Add(_RowWithEvent());

        var act = async () => sync ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which.Error.Should().BeSameAs(_Refused);
        evidence.Calls.Should().Be(1, "the handler already gave its answer, so nothing replays the save");
        evidence.Completions.Should().Be(0);
        evidence.Failures.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        (await _CountRowsAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_throw_the_joined_error_when_the_refused_block_left_a_row_the_database_rejects(bool sync)
    {
        // given: a joined block never clears its owner's tracker, so the refused row is still there for the save
        await using var connection = fixture.CreateConnection();
        await using var provider = await _CreateProviderAsync(connection);
        var evidence = provider.GetRequiredService<HandlerEvidence>();
        evidence.LeavesDuplicateRow = true;
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RefusedSaveDbContext>();
        db.Rows.Add(_RowWithEvent());

        // when
        var act = async () => sync ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then: the refusal is the answer, not the constraint its leftover row would break
        (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which.Error.Should().BeSameAs(_Refused);
        evidence.Calls.Should().Be(1);
        evidence.Failures.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        (await _CountRowsAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_leave_the_answer_to_the_owner_when_the_save_joins_its_transaction(bool sync)
    {
        await using var connection = fixture.CreateConnection();
        await using var provider = await _CreateProviderAsync(connection);
        var evidence = provider.GetRequiredService<HandlerEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RefusedSaveDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var saved = 0;

        var act = async () =>
            await factory.RunAsync(
                db,
                async (_, ct) =>
                {
                    db.Rows.Add(_RowWithEvent());
                    // ReSharper disable once MethodHasAsyncOverloadWithCancellation
                    saved = sync ? db.SaveChanges() : await db.SaveChangesAsync(ct);
                },
                AbortToken
            );

        (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which.Error.Should().BeSameAs(_Refused);
        saved.Should().Be(1, "the save itself succeeded inside the owner's transaction");
        evidence.Calls.Should().Be(1);
        evidence.Failures.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        (await _CountRowsAsync(provider)).Should().Be(0);
    }

    private async Task<ServiceProvider> _CreateProviderAsync(DbConnection connection)
    {
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HandlerEvidence>();
        services.AddScoped<IDomainEventHandler<RefusedRowSaved>, RefusingHandler>();
        services
            .AddHeadlessDbContext<RefusedSaveDbContext>(options =>
            {
                fixture.UseConnection(options, connection);
                options.ReplaceService<IExecutionStrategyFactory, RetryEveryFaultOnceFactory>();

                // A replaced service gives this context its own internal provider, and EF Core fails every later
                // context in the process once it has cached twenty of them.
                options.EnableServiceProviderCaching(false);
            })
            .AddDomainEvents();
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Each test uses its own table contents: the fixture's database starts empty, and no test commits a row.
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RefusedSaveDbContext>().Database.EnsureCreatedAsync(AbortToken);

        return provider;
    }

    private static async Task<int> _CountRowsAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();

        return await scope
            .ServiceProvider.GetRequiredService<RefusedSaveDbContext>()
            .Rows.AsNoTracking()
            .CountAsync(AbortToken);
    }

    private static RefusedSaveRow _RowWithEvent()
    {
        var row = new RefusedSaveRow { Id = Guid.NewGuid(), Name = "refused" };
        row.Emit(new RefusedRowSaved());

        return row;
    }

    private sealed class HandlerEvidence
    {
        public bool LeavesDuplicateRow { get; set; }

        public int Calls { get; set; }

        public int Completions { get; set; }

        public List<UnitOfWorkFailureReason> Failures { get; } = [];
    }

    private sealed class RefusingHandler(RefusedSaveDbContext db, IUnitOfWorkFactory factory, HandlerEvidence evidence)
        : IDomainEventHandler<RefusedRowSaved>
    {
        public async ValueTask HandleAsync(
            EventContext<RefusedRowSaved> context,
            CancellationToken cancellationToken = default
        )
        {
            evidence.Calls++;

            // The handler calls a command and ignores its answer.
            _ = await factory.RunAsync<Result>(
                db,
                (unit, _) =>
                {
                    unit.OnCompleted(() =>
                    {
                        evidence.Completions++;

                        return ValueTask.CompletedTask;
                    });
                    unit.OnFailed(failure =>
                    {
                        evidence.Failures.Add(failure.Reason);

                        return ValueTask.CompletedTask;
                    });

                    if (evidence.LeavesDuplicateRow)
                    {
                        db.Rows.Add(new RefusedSaveRow { Id = Guid.NewGuid(), Name = "refused" });
                    }

                    return Task.FromResult<Result>(_Refused);
                },
                cancellationToken
            );
        }
    }

    private sealed class RetryEveryFaultOnce(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => true;
    }

    private sealed class RetryEveryFaultOnceFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryEveryFaultOnce(dependencies);
    }
}

public interface ISavePipelineReturnedErrorFixture
{
    DbConnection CreateConnection();

    void UseConnection(DbContextOptionsBuilder options, DbConnection connection);
}

public sealed record RefusedRowSaved;

public sealed class RefusedSaveRow : AggregateRoot<Guid>
{
    public required string Name { get; init; }

    public void Emit(object domainEvent) => AddDomainEvent(domainEvent);
}

public sealed class RefusedSaveDbContext(DbContextOptions<RefusedSaveDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<RefusedSaveRow> Rows => Set<RefusedSaveRow>();

    public override string? DefaultSchema => null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<RefusedSaveRow>().HasIndex(row => row.Name).IsUnique();
    }
}

[UsedImplicitly]
public sealed class PostgreSqlSavePipelineReturnedErrorFixture
    : HeadlessPostgreSqlFixture,
        ISavePipelineReturnedErrorFixture
{
    public DbConnection CreateConnection() => new NpgsqlConnection(ConnectionString);

    public void UseConnection(DbContextOptionsBuilder options, DbConnection connection) =>
        options.UseNpgsql(connection);
}

[UsedImplicitly]
public sealed class SqlServerSavePipelineReturnedErrorFixture
    : HeadlessSqlServerFixture,
        ISavePipelineReturnedErrorFixture
{
    public DbConnection CreateConnection() => new SqlConnection(ConnectionString);

    public void UseConnection(DbContextOptionsBuilder options, DbConnection connection) =>
        options.UseSqlServer(connection);
}

/// <summary>An in-memory database lives as long as the test's one open connection.</summary>
[UsedImplicitly]
public sealed class SqliteSavePipelineReturnedErrorFixture : ISavePipelineReturnedErrorFixture
{
    public DbConnection CreateConnection() => new SqliteConnection("Data Source=:memory:");

    public void UseConnection(DbContextOptionsBuilder options, DbConnection connection) =>
        options.UseSqlite(connection);
}

public sealed class PostgreSqlSavePipelineReturnedErrorTests(PostgreSqlSavePipelineReturnedErrorFixture fixture)
    : SavePipelineReturnedErrorTests<PostgreSqlSavePipelineReturnedErrorFixture>(fixture),
        IClassFixture<PostgreSqlSavePipelineReturnedErrorFixture>;

public sealed class SqlServerSavePipelineReturnedErrorTests(SqlServerSavePipelineReturnedErrorFixture fixture)
    : SavePipelineReturnedErrorTests<SqlServerSavePipelineReturnedErrorFixture>(fixture),
        IClassFixture<SqlServerSavePipelineReturnedErrorFixture>;

public sealed class SqliteSavePipelineReturnedErrorTests(SqliteSavePipelineReturnedErrorFixture fixture)
    : SavePipelineReturnedErrorTests<SqliteSavePipelineReturnedErrorFixture>(fixture),
        IClassFixture<SqliteSavePipelineReturnedErrorFixture>;
