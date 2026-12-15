using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Tests.Fixture;

public class AuditTestDbContext(DbContextOptions options, IOptions<AuditLogStorageOptions> auditLogStorage)
    : HeadlessDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<GeneratedOrder> GeneratedOrders => Set<GeneratedOrder>();

    public DbSet<GeneratedOrderLine> GeneratedOrderLines => Set<GeneratedOrderLine>();

    public DbSet<VersionedOrder> VersionedOrders => Set<VersionedOrder>();

    public DbSet<ImportedNote> ImportedNotes => Set<ImportedNote>();

    public override string DefaultSchema => "";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Order>(b =>
        {
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
            b.Property(e => e.Email).IsAuditSensitive();
        });
        modelBuilder.Entity<GeneratedOrder>(b =>
        {
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedOnAdd();
        });
        modelBuilder.Entity<GeneratedOrderLine>(b =>
        {
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedOnAdd();
            b.HasOne(e => e.Order).WithMany().HasForeignKey(e => e.GeneratedOrderId);
        });
        modelBuilder.Entity<VersionedOrder>(b =>
        {
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
            b.Property(e => e.NameUpper).HasComputedColumnSql("upper(\"CustomerName\")", stored: true);
            b.ConfigureConcurrencyStamp();
        });
        modelBuilder.Entity<ImportedNote>(b =>
        {
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
        });
        modelBuilder.ConfigureHeadlessAuditLog(
            auditLogStorage.Value,
            HeadlessStorageNaming.ForProvider(Database.ProviderName)
        );

        // SQLite doesn't support ValueGeneratedOnAdd on composite-key columns (no sequence support).
        // Override to use a single-column PK so SQLite ROWID auto-increment works.
        modelBuilder.Entity<AuditLogEntry>(b =>
        {
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).ValueGeneratedOnAdd();
        });
    }
}
