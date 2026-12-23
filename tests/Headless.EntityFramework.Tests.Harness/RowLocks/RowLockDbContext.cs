// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests.RowLocks;

/// <summary>
/// Orders with a required customer, a line collection, a concurrency column, and two query filters: the tenant, and one
/// that joins the customer. The remaining entities have the mappings a row lock must refuse.
/// </summary>
public sealed class RowLockDbContext(DbContextOptions<RowLockDbContext> options, string? tenantId = null)
    : DbContext(options)
{
    public const string DefaultTenant = "tenant-a";

    public string TenantId { get; } = tenantId ?? DefaultTenant;

    public DbSet<LockOrder> Orders => Set<LockOrder>();

    public DbSet<LockCustomer> Customers => Set<LockCustomer>();

    public DbSet<LockOrderLine> Lines => Set<LockOrderLine>();

    public DbSet<LockShape> Shapes => Set<LockShape>();

    public DbSet<LockOrderSummary> Summaries => Set<LockOrderSummary>();

    public DbSet<LockReading> Readings => Set<LockReading>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LockCustomer>().ToTable("LockCustomers");
        modelBuilder.Entity<LockOrderLine>().ToTable("LockOrderLines");

        modelBuilder.Entity<LockOrder>(order =>
        {
            order.ToTable("LockOrders");
            order.Property(x => x.Code).HasMaxLength(64);
            order.HasIndex(x => x.Code);
            order.HasOne(x => x.Customer).WithMany().HasForeignKey(x => x.CustomerId);
            order.HasMany(x => x.Lines).WithOne().HasForeignKey(x => x.OrderId);
            order.HasQueryFilter("Tenant", x => x.TenantId == TenantId);
            order.HasQueryFilter("ActiveCustomer", x => x.Customer!.IsActive);

            if (Database.IsNpgsql())
            {
                order.Property<uint>("Version").IsRowVersion();
            }
            else if (Database.IsSqlServer())
            {
                order.Property<byte[]>("Version").IsRowVersion();
            }
        });

        modelBuilder.Entity<LockShape>().UseTptMappingStrategy().ToTable("LockShapes");
        modelBuilder.Entity<LockCircle>().ToTable("LockCircles");
        modelBuilder.Entity<LockReading>().ToTable("LockReadings").HasNoKey();
        modelBuilder.Entity<LockOrderSummary>().ToView("LockOrderSummaries").HasNoKey();
    }
}

public sealed class LockOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string TenantId { get; set; } = RowLockDbContext.DefaultTenant;

    public string Code { get; set; } = "";

    public int Quantity { get; set; }

    public Guid CustomerId { get; set; }

    public LockCustomer? Customer { get; set; }

    public List<LockOrderLine> Lines { get; set; } = [];
}

public sealed class LockCustomer
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public bool IsActive { get; set; } = true;

    public int Visits { get; set; }
}

public sealed class LockOrderLine
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrderId { get; set; }

    public int Quantity { get; set; }
}

public class LockShape
{
    public Guid Id { get; set; } = Guid.NewGuid();
}

public sealed class LockCircle : LockShape
{
    public int Radius { get; set; }
}

public sealed class LockOrderSummary
{
    public Guid OrderId { get; set; }
}

public sealed class LockReading
{
    public int Value { get; set; }
}
