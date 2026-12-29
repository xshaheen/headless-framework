// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region context
public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderHistoryEntry> OrderHistory => Set<OrderHistoryEntry>();

    public DbSet<ProductSales> ProductSales => Set<ProductSales>();

    public override string? DefaultSchema => null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // adds the tenant filter, so a query never sees another tenant's rows
        modelBuilder.ConfigureHeadlessPermissions(this);
        modelBuilder.ConfigureHeadlessSettings(this);

        modelBuilder.Entity<Order>(order =>
        {
            order.Property(x => x.Reference).HasMaxLength(Order.KeyMaxLength);
            order.Property(x => x.ProductId).HasMaxLength(Order.KeyMaxLength);
            order.HasIndex(x => new { x.TenantId, x.Reference }).IsUnique();
        });
        modelBuilder.Entity<ProductSales>(sales =>
        {
            sales.Property(x => x.ProductId).HasMaxLength(Order.KeyMaxLength);
            sales.HasIndex(x => new { x.TenantId, x.ProductId }).IsUnique();
        });
    }
}

#endregion
