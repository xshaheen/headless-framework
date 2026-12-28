// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Authentication;
using Headless.UnitOfWork;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Contract implemented by each provider fixture (InMemory, PostgreSQL, SQL Server) that drives
/// <see cref="AuthenticationConformanceTests{TFixture}"/>.
/// </summary>
public interface IAuthenticationFixture
{
    /// <summary>Configures the storage provider under test using unique table names when applicable.</summary>
    void ConfigureStorage(
        HeadlessAuthenticationSetupBuilder setup,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider
    );

    /// <summary>
    /// Advances the store's notion of elapsed time by <paramref name="by"/> (advancing the fake clock for InMemory,
    /// or shifting stored timestamp columns backward by <paramref name="by"/> on relational engines so database-clock
    /// expiry and grace-window checks run deterministically without real waits).
    /// </summary>
    Task AdvanceStoreClockAsync(
        TimeSpan by,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Provisions schema objects when the provider uses <c>SchemaRunner</c> (no-op for in-memory).
    /// </summary>
    Task ProvisionSchemaAsync(IServiceProvider services, CancellationToken cancellationToken);

    /// <summary>Runs <paramref name="operation"/> in a unit the provider's stores can join, through <c>RunAsync</c>.</summary>
    Task RunUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Begins an owned unit the provider's stores can join, for a test that holds two units open at once or ends one
    /// by hand.
    /// </summary>
    Task<TestUnit> BeginUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken);

    /// <summary>
    /// Begins an owned unit the provider's stores must refuse: one on another database of the same server, or one on a
    /// database transaction for a provider that has no database.
    /// </summary>
    Task<TestUnit> BeginIncompatibleUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken);

    /// <summary>Enlists a transaction the test commits itself, in a unit the provider's stores can join.</summary>
    Task<TestUnit> EnlistObservedUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken);
}

/// <summary>
/// A unit of work with the connection it runs on and, for an observed unit, the transaction its caller commits.
/// </summary>
public sealed class TestUnit(IUnitOfWork unit, DbConnection? connection = null, DbTransaction? transaction = null)
    : IAsyncDisposable
{
    public IUnitOfWork Unit { get; } = unit;

    /// <summary>Commits the caller's transaction when there is one, then completes the unit.</summary>
    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        await Unit.CompleteAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Unit.DisposeAsync();

        if (transaction is not null)
        {
            await transaction.DisposeAsync();
        }

        if (connection is not null)
        {
            await connection.DisposeAsync();
        }
    }
}
