// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Tabular;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>InMemory leaf fixture for the shared tabular import conformance suite.</summary>
public sealed class InMemoryTabularFixture : ITabularImportFixture
{
    public FakeTimeProvider TimeProvider { get; } = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));

    public bool IsRelational => false;

    public void ConfigureTabular(HeadlessTabularImportsSetupBuilder setup)
    {
        setup.UseInMemory();
    }

    public void RegisterClock(IServiceCollection services)
    {
        services.AddSingleton<TimeProvider>(TimeProvider);
    }

    public Task ResetAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AdvanceStoreClockAsync(
        string tenantId,
        string importId,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        TimeProvider.Advance(by);
        return Task.CompletedTask;
    }

    public Task AgeRunsUpdatedAtAsync(
        IReadOnlyCollection<(string TenantId, string ImportId)> runs,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        TimeProvider.Advance(by);
        return Task.CompletedTask;
    }

    public DbConnection? CreateConnection() => null;

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection? connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    ) => factory.RunAsync((unit, _) => operation(unit), cancellationToken);
}
