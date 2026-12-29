// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Sql;

public sealed class RelationalJobsEnlistmentTests : TestBase
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("headless-jobs-sql-");

    [Fact]
    public async Task should_accept_the_live_connection_and_transaction_of_the_configured_database()
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);

        var act = () => _Provider().ValidateContext(_Resource(caller, transaction));

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_refuse_a_transaction_on_another_database()
    {
        await using var caller = await _OpenAsync("other.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);

        var act = () => _Provider().ValidateContext(_Resource(caller, transaction));

        act.Should().Throw<InvalidOperationException>().WithMessage("*belongs to another database*");
    }

    [Fact]
    public async Task should_refuse_a_completed_transaction()
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);
        var resource = _Resource(caller, transaction);
        resource.IsTransactionCompleted.Returns(true);

        var act = () => _Provider().ValidateContext(resource);

        act.Should().Throw<InvalidOperationException>().WithMessage("*live, open caller connection*");
    }

    [Fact]
    public async Task should_refuse_a_transaction_of_another_connection()
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var other = await _OpenAsync("jobs.db");
        await using var transaction = await other.BeginTransactionAsync(AbortToken);

        var act = () => _Provider().ValidateContext(_Resource(caller, transaction));

        act.Should().Throw<InvalidOperationException>().WithMessage("*live, open caller connection*");
    }

    [Fact]
    public async Task should_refuse_a_closed_connection()
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);
        var resource = _Resource(caller, transaction);
        resource.Connection.Returns(_Connection("jobs.db"));

        var act = () => _Provider().ValidateContext(resource);

        act.Should().Throw<InvalidOperationException>().WithMessage("*live, open caller connection*");
    }

    [Theory]
    [InlineData(nameof(CoordinatedContextValidation.Keyed))]
    [InlineData(nameof(CoordinatedContextValidation.Idempotency))]
    public async Task should_refuse_a_keyed_write_on_a_store_without_keyed_support(string validation)
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);

        var act = () =>
            _Provider()
                .ValidateContext(_Resource(caller, transaction), Enum.Parse<CoordinatedContextValidation>(validation));

        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task should_accept_a_signal_write_on_sqlite()
    {
        await using var caller = await _OpenAsync("jobs.db");
        await using var transaction = await caller.BeginTransactionAsync(AbortToken);

        var act = () =>
            _Provider().ValidateContext(_Resource(caller, transaction), CoordinatedContextValidation.Signal);

        act.Should().NotThrow();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);

        return base.DisposeAsyncCore();
    }

    private SqliteConnection _Connection(string file)
    {
        return new SqliteConnection($"Data Source={Path.Combine(_directory.FullName, file)}");
    }

    private async Task<SqliteConnection> _OpenAsync(string file)
    {
        var connection = _Connection(file);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static IRelationalUnitOfWorkResource _Resource(DbConnection connection, DbTransaction transaction)
    {
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.Connection.Returns(connection);
        resource.Transaction.Returns(transaction);

        return resource;
    }

    // Shaped like the SQLite registration, with only the members enlistment validation reads.
    private RelationalJobPersistenceProvider _Provider()
    {
        var provider = new RelationalJobsProvider(
            SqliteDialect.Instance,
            "Sqlite",
            "Headless.Jobs.Sqlite",
            "jobs-storage-sqlite",
            BeginOwnedUnit: static (_, _, _) => throw new NotSupportedException(),
            AddUnitOfWork: static _ => { },
            SchemaContribution: static (_, _) => throw new NotSupportedException()
        )
        {
            SupportsKeyedAndIdempotency = false,
        };
        var storage = RelationalJobsStorage.Create(
            provider,
            () => _Connection("jobs.db"),
            commandTimeoutSeconds: 30,
            schema: "jobs"
        );

        return new RelationalJobPersistenceProvider(
            storage,
            TimeProvider.System,
            Substitute.For<IGuidGenerator>(),
            Substitute.For<IJobsOwnerIdentity>(),
            new SchedulerOptionsBuilder(),
            NullLogger<RelationalJobPersistenceProvider>.Instance
        );
    }
}
