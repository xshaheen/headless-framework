// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Features;
using Headless.Permissions;
using Headless.Settings;
using Microsoft.EntityFrameworkCore;

namespace Headless.Request.Benchmarks;

internal static class Names
{
    public const string ReadPermission = "Orders.Read";
    public const string EditPermission = "Orders.Edit";
    public const string Role = "clerk";
}

internal static class OrderKeys
{
    public static readonly Permission Read = new(Names.ReadPermission);
    public static readonly Permission Edit = new(Names.EditPermission);
    public static readonly Feature<bool> Discounts = new("Orders.Discounts");
    public static readonly Setting<string> Currency = new("Orders.Currency", SettingScope.Tenant);
}

public sealed record CreateOrder(string CustomerName, decimal Amount, string[] Tags);

public sealed record OrderView(Guid Id, string CustomerName, decimal Amount, string[] Tags, string Currency);

public sealed record Catalog(string Name, decimal[] Prices);

/// <summary>A tenant-owned aggregate with a creation stamp: the row a typical write request adds.</summary>
public sealed class Order : AggregateRoot<Guid>, IMultiTenant, ICreateAudit
{
    public required string CustomerName { get; init; }

    public required decimal Amount { get; init; }

    public string? TenantId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(b =>
        {
            b.ToTable("orders", "public");
            b.Property(e => e.Id).ValueGeneratedNever();
            b.Property(e => e.CustomerName).HasMaxLength(200);
            b.Property(e => e.TenantId).HasMaxLength(64);
        });
    }
}

public abstract class HeadlessOrdersDbContext(DbContextOptions options) : HeadlessDbContext(options)
{
    public override string DefaultSchema => "public";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        Order.Configure(modelBuilder);
        base.OnModelCreating(modelBuilder);
    }
}

/// <summary>The default registration: a context and its options per request.</summary>
public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : HeadlessOrdersDbContext(options);

/// <summary>The same context leased from a pool, so the difference is what creating one per request costs.</summary>
public sealed class PooledOrdersDbContext(DbContextOptions<PooledOrdersDbContext> options)
    : HeadlessOrdersDbContext(options);

/// <summary>The same table through EF Core alone, so the difference is the framework's own share of a save.</summary>
public sealed class PlainOrdersDbContext(DbContextOptions<PlainOrdersDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        Order.Configure(modelBuilder);
    }
}

internal sealed class OrderDefinitions
    : IPermissionDefinitionProvider,
        IFeatureDefinitionProvider,
        ISettingDefinitionProvider
{
    // An application defines many names and a request checks a few of them.
    private const int _Others = 50;

    public void Define(IPermissionDefinitionContext context)
    {
        var group = context.AddGroup("Orders");
        group.AddChild(OrderKeys.Read);
        group.AddChild(OrderKeys.Edit);

        for (var i = 0; i < _Others; i++)
        {
            group.AddChild(Permission.FromRuntimeName(string.Create(CultureInfo.InvariantCulture, $"Orders.Other{i}")));
        }
    }

    public void Define(IFeatureDefinitionContext context)
    {
        var group = context.AddGroup("Orders");
        group.AddChild(OrderKeys.Discounts, defaultValue: false);

        for (var i = 0; i < _Others; i++)
        {
            group.AddChild(
                Feature.FromRuntimeName<bool>(string.Create(CultureInfo.InvariantCulture, $"Orders.Other{i}")),
                defaultValue: false
            );
        }
    }

    public void Define(ISettingDefinitionContext context)
    {
        context.Add(OrderKeys.Currency, "USD");

        for (var i = 0; i < _Others; i++)
        {
            context.Add(
                Setting.FromRuntimeName<string>(string.Create(CultureInfo.InvariantCulture, $"Orders.Other{i}")),
                "x"
            );
        }
    }
}
