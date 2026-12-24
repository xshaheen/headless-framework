// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Notifications;
using Headless.Notifications.InMemory;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>In-memory fixture for running the shared notification ledger conformance suite.</summary>
public sealed class InMemoryNotificationLedgerFixture : INotificationLedgerFixture
{
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    public bool IsRelational => false;

    public void ConfigureNotifications(HeadlessNotificationsSetupBuilder setup)
    {
        setup.Services.AddSingleton<TimeProvider>(Clock);
        setup.UseInMemory();
    }

    public DbConnection? CreateConnection() => null;

    public async ValueTask<(IUnitOfWork Unit, DbConnection? Connection)> BeginEnlistableUnitAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        var unit = await factory.BeginAsync(cancellationToken);

        return (unit, null);
    }

    public Task ShiftLeaseIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        Clock.Advance(by);

        return Task.CompletedTask;
    }

    public Task ShiftUpdatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        Clock.Advance(by);

        return Task.CompletedTask;
    }
}
