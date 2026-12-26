// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region keys
public static class OrderPermissions
{
    public static readonly Permission View = new("Orders.View");
    public static readonly Permission Place = new("Orders.Place");
}

public static class OrderSettings
{
    public static readonly Setting<int> MaxQuantity = new("Orders.MaxQuantity", SettingScope.Tenant);
}

public static class OrderCache
{
    // The cache is shared by every tenant, so the key of a tenant's value names the tenant.
    public static readonly CacheEntry<(string? TenantId, Guid OrderId), OrderView> View = new("orders", key =>
        $"{key.TenantId}/{key.OrderId}"
    );
}

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}

#endregion

#region definitions
public sealed class OrderPermissionDefinitions : IPermissionDefinitionProvider
{
    public void Define(IPermissionDefinitionContext context)
    {
        var orders = context.AddGroup("Orders");
        orders.AddChild(OrderPermissions.View);
        orders.AddChild(OrderPermissions.Place);
    }
}

public sealed class OrderSettingDefinitions : ISettingDefinitionProvider
{
    public void Define(ISettingDefinitionContext context) => context.Add(OrderSettings.MaxQuantity, 100);
}

#endregion
