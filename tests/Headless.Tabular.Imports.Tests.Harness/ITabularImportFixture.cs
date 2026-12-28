// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Tabular;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>Provider fixture contract implemented by InMemory, PostgreSQL, and SQL Server tabular test suites.</summary>
public interface ITabularImportFixture
{
    bool IsRelational { get; }

    void ConfigureTabular(HeadlessTabularImportsSetupBuilder setup);

    /// <summary>Clears ledger rows left by earlier tests sharing the fixture's store.</summary>
    Task ResetAsync(CancellationToken cancellationToken);

    /// <summary>Advances the store's notion of time so expiry and lease deadlines elapse without real waits.</summary>
    Task AdvanceStoreClockAsync(string tenantId, string importId, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>Ages <c>UpdatedAt</c> for the specified runs so retention windows elapse without real waits.</summary>
    Task AgeRunsUpdatedAtAsync(
        IReadOnlyCollection<(string TenantId, string ImportId)> runs,
        TimeSpan by,
        CancellationToken cancellationToken
    );

    /// <summary>Opens a relational connection matching the store's database when <see cref="IsRelational" /> is true.</summary>
    DbConnection? CreateConnection();

    /// <summary>
    /// Runs <paramref name="operation"/> through <c>RunAsync</c> in an owned unit over <paramref name="connection" />
    /// (or a resource-less unit for InMemory).
    /// </summary>
    Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection? connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    );
}
