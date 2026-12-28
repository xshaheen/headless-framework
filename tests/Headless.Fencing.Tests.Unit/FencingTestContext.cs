// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Builds the Core lease services over a substituted store and a settable tenant.</summary>
internal sealed class FencingTestContext
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);

    public FencingTestContext()
    {
        var monitor = Substitute.For<IOptionsMonitor<FencingOptions>>();
        monitor.CurrentValue.Returns(_ => Options);

        Resolver = new LeaseRequestResolver(Tenant, monitor);
        Alerts = new LeaseTakeoverAlerts(monitor, Logs.CreateLogger<LeaseTakeoverAlerts>());
        Feature = new UnitOfWorkLeasesFeature(Resolver, Store, Alerts);
        Leases = new FencedLeases(
            Resolver,
            Store,
            Alerts,
            monitor,
            TimeProvider.System,
            Logs.CreateLogger<FencedLeases>()
        );
    }

    public FencingOptions Options { get; } = new();

    public MutableCurrentTenant Tenant { get; } = new();

    public ILeaseStore Store { get; } = Substitute.For<ILeaseStore>();

    public LeaseRequestResolver Resolver { get; }

    /// <summary>Every entry the takeover alerts log, so a test can assert on the level, event, and message.</summary>
    public RecordingLoggerProvider Logs { get; } = new();

    public LeaseTakeoverAlerts Alerts { get; }

    public UnitOfWorkLeasesFeature Feature { get; }

    public FencedLeases Leases { get; }

    /// <summary>
    /// Matches the grant options a takeover-only overload builds: the takeover choice and no holder.
    /// Call it only inside a substitute's call specification.
    /// </summary>
    public static LeaseGrantOptions TakeoverOnly(LeaseTakeover takeover)
    {
        return Arg.Is<LeaseGrantOptions>(options => options.Takeover == takeover && options.Holder == null);
    }

    /// <summary>An active unit over a live relational resource: every refusal gate passes.</summary>
    public static (IUnitOfWork Unit, IRelationalUnitOfWorkResource Resource) ActiveUnit(bool isOwned = true)
    {
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.IsOwned.Returns(isOwned);
        resource.IsTransactionCompleted.Returns(false);
        resource.Transaction.Returns(Substitute.For<DbTransaction>());

        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.Resource.Returns(resource);

        return (unit, resource);
    }
}

internal sealed class MutableCurrentTenant : ICurrentTenant
{
    public bool IsAvailable => Id is not null;

    public string? Id { get; set; }

    public string? Name => null;

    public IDisposable Change(string? id, string? name = null)
    {
        var previous = Id;
        Id = id;

        return new Restore(this, previous);
    }

    private sealed class Restore(MutableCurrentTenant tenant, string? previous) : IDisposable
    {
        public void Dispose() => tenant.Id = previous;
    }
}
