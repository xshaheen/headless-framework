// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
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
}
