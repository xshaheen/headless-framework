// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed partial class AuditDeferredSnapshotTests : TestBase
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task should_preserve_complex_properties_and_collections_across_deferred_audit_save(
        bool synchronous,
        bool acceptAllChangesOnSuccess
    )
    {
        // given
        await using var harness = await Harness.CreateAsync();

        var orderId = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
            seedDb.Orders.Add(
                new ComplexOrder
                {
                    Id = orderId,
                    Label = "Initial",
                    Total = new Money(100m, "USD"),
                    UnchangedCost = new Money(10m, "USD"),
                    Discount = null,
                    Fee = new Money(5m, "USD"),
                    Shipping = new DeliveryInfo
                    {
                        Recipient = "Alice",
                        Destination = new DeliveryLocation
                        {
                            City = "Cairo",
                            Coordinates = new Coordinates { Latitude = 30.04, Longitude = 31.23 },
                        },
                        AlternateDestination = new DeliveryLocation
                        {
                            City = "Alexandria",
                            Coordinates = new Coordinates { Latitude = 31.20, Longitude = 29.92 },
                        },
                    },
                    Lines = [new OrderLine { Sku = "A", Quantity = 1 }, new OrderLine { Sku = "B", Quantity = 2 }],
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();

        var order = await db.Orders.SingleAsync(x => x.Id == orderId, AbortToken);
        var generated = new GeneratedReceipt { Reference = "REC-1" };
        db.Receipts.Add(generated);

        // Modify required Money, null->non-null Money, non-null->null Money, nested complex property,
        // nested nullable complex property, and complex collection (modify, remove, add).
        order.Total = new Money(250m, "EUR");
        order.Discount = new Money(15m, "EUR");
        order.Fee = null;
        order.Shipping = new DeliveryInfo
        {
            Recipient = "Alice",
            Destination = new DeliveryLocation
            {
                City = "Giza",
                Coordinates = new Coordinates { Latitude = 29.98, Longitude = 31.23 },
            },
            AlternateDestination = null,
        };
        order.Lines[0].Quantity = 10;
        order.Lines.RemoveAt(1);
        order.Lines.Add(new OrderLine { Sku = "C", Quantity = 3 });
        order.Lines.Add(new OrderLine { Sku = "D", Quantity = 4 });

        // when
        var saved = synchronous
            ? db.SaveChanges(acceptAllChangesOnSuccess)
            : await db.SaveChangesAsync(acceptAllChangesOnSuccess, AbortToken);

        // then 1: database rows (both the modified order and the added receipt with its deferred audit row)
        saved.Should().Be(2);
        var generatedId = acceptAllChangesOnSuccess
            ? generated.Id
            : db.Entry(generated).Property(g => g.Id).CurrentValue;
        generatedId.Should().BePositive();

        await using (var verifyScope = harness.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
            var persisted = await verifyDb.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId, AbortToken);
            persisted.Total.Should().Be(new Money(250m, "EUR"));
            persisted.UnchangedCost.Should().Be(new Money(10m, "USD"));
            persisted.Discount.Should().Be(new Money(15m, "EUR"));
            persisted.Fee.Should().BeNull();
            persisted.Shipping.Recipient.Should().Be("Alice");
            persisted.Shipping.Destination.City.Should().Be("Giza");
            persisted.Shipping.Destination.Coordinates.Latitude.Should().Be(29.98);
            persisted.Shipping.Destination.Coordinates.Longitude.Should().Be(31.23);
            persisted.Shipping.AlternateDestination.Should().BeNull();
            persisted
                .Lines.Should()
                .BeEquivalentTo(
                    [
                        new OrderLine { Sku = "A", Quantity = 10 },
                        new OrderLine { Sku = "C", Quantity = 3 },
                        new OrderLine { Sku = "D", Quantity = 4 },
                    ],
                    options => options.WithStrictOrdering()
                );

            var allAuditRows = await verifyDb.AuditRows.AsNoTracking().ToListAsync(AbortToken);
            allAuditRows
                .Should()
                .ContainSingle(r => r.EntityType == typeof(GeneratedReceipt).FullName)
                .Which.EntityId.Should()
                .Be(generatedId.ToString(CultureInfo.InvariantCulture));
        }

        // then 2: live tracked entity in memory
        order.Total.Should().Be(new Money(250m, "EUR"));
        order.UnchangedCost.Should().Be(new Money(10m, "USD"));
        order.Discount.Should().Be(new Money(15m, "EUR"));
        order.Fee.Should().BeNull();
        order.Shipping.Recipient.Should().Be("Alice");
        order.Shipping.Destination.City.Should().Be("Giza");
        order.Shipping.Destination.Coordinates.Latitude.Should().Be(29.98);
        order.Shipping.Destination.Coordinates.Longitude.Should().Be(31.23);
        order.Shipping.AlternateDestination.Should().BeNull();
        order
            .Lines.Should()
            .BeEquivalentTo(
                [
                    new OrderLine { Sku = "A", Quantity = 10 },
                    new OrderLine { Sku = "C", Quantity = 3 },
                    new OrderLine { Sku = "D", Quantity = 4 },
                ],
                options => options.WithStrictOrdering()
            );

        // then 3: tracker entry state (CurrentValue, OriginalValue, IsModified)
        var entry = db.Entry(order);
        var totalEntry = entry.ComplexProperty(e => e.Total);
        var unchangedEntry = entry.ComplexProperty(e => e.UnchangedCost);
        var discountEntry = entry.ComplexProperty(e => e.Discount);
        var feeEntry = entry.ComplexProperty(e => e.Fee);
        var shippingEntry = entry.ComplexProperty(e => e.Shipping);
        var destinationEntry = shippingEntry.ComplexProperty(s => s.Destination);
        var coordinatesEntry = destinationEntry.ComplexProperty(d => d.Coordinates);
        var alternateEntry = shippingEntry.ComplexProperty(s => s.AlternateDestination);
        var linesEntry = entry.ComplexCollection(e => e.Lines);

        if (acceptAllChangesOnSuccess)
        {
            entry.State.Should().Be(EntityState.Unchanged);
            db.Entry(generated).State.Should().Be(EntityState.Unchanged);

            totalEntry.IsModified.Should().BeFalse();
            totalEntry.Property(m => m.Amount).CurrentValue.Should().Be(250m);
            totalEntry.Property(m => m.Amount).OriginalValue.Should().Be(250m);
            totalEntry.Property(m => m.Amount).IsModified.Should().BeFalse();
            totalEntry.Property(m => m.CurrencyCode).CurrentValue.Should().Be("EUR");
            totalEntry.Property(m => m.CurrencyCode).OriginalValue.Should().Be("EUR");
            totalEntry.Property(m => m.CurrencyCode).IsModified.Should().BeFalse();

            unchangedEntry.IsModified.Should().BeFalse();

            discountEntry.IsModified.Should().BeFalse();
            discountEntry.CurrentValue.Should().Be(new Money(15m, "EUR"));
            discountEntry.Property(m => m!.Amount).CurrentValue.Should().Be(15m);
            discountEntry.Property(m => m!.Amount).OriginalValue.Should().Be(15m);
            entry.OriginalValues["Discount"].Should().Be(new Money(15m, "EUR"));

            feeEntry.IsModified.Should().BeFalse();
            feeEntry.CurrentValue.Should().BeNull();
            entry.OriginalValues["Fee"].Should().BeNull();

            destinationEntry.Property(d => d.City).CurrentValue.Should().Be("Giza");
            destinationEntry.Property(d => d.City).OriginalValue.Should().Be("Giza");
            destinationEntry.Property(d => d.City).IsModified.Should().BeFalse();
            coordinatesEntry.Property(c => c.Latitude).CurrentValue.Should().Be(29.98);
            coordinatesEntry.Property(c => c.Latitude).OriginalValue.Should().Be(29.98);
            coordinatesEntry.Property(c => c.Latitude).IsModified.Should().BeFalse();
            alternateEntry.IsModified.Should().BeFalse();
            alternateEntry.CurrentValue.Should().BeNull();

            linesEntry.IsModified.Should().BeFalse();
            ((IList<OrderLine>?)entry.OriginalValues[linesEntry.Metadata])
                .Should()
                .BeEquivalentTo(
                    [
                        new OrderLine { Sku = "A", Quantity = 10 },
                        new OrderLine { Sku = "C", Quantity = 3 },
                        new OrderLine { Sku = "D", Quantity = 4 },
                    ],
                    options => options.WithStrictOrdering()
                );
        }
        else
        {
            entry.State.Should().Be(EntityState.Modified);
            db.Entry(generated).State.Should().Be(EntityState.Added);
            db.Entry(generated).Property(g => g.Id).CurrentValue.Should().Be(generatedId);

            totalEntry.IsModified.Should().BeTrue();
            totalEntry.Property(m => m.Amount).CurrentValue.Should().Be(250m);
            totalEntry.Property(m => m.Amount).OriginalValue.Should().Be(100m);
            totalEntry.Property(m => m.Amount).IsModified.Should().BeTrue();
            totalEntry.Property(m => m.CurrencyCode).CurrentValue.Should().Be("EUR");
            totalEntry.Property(m => m.CurrencyCode).OriginalValue.Should().Be("USD");
            totalEntry.Property(m => m.CurrencyCode).IsModified.Should().BeTrue();

            unchangedEntry.IsModified.Should().BeFalse();
            unchangedEntry.Property(m => m.Amount).CurrentValue.Should().Be(10m);
            unchangedEntry.Property(m => m.Amount).OriginalValue.Should().Be(10m);
            unchangedEntry.Property(m => m.Amount).IsModified.Should().BeFalse();

            discountEntry.IsModified.Should().BeTrue();
            discountEntry.CurrentValue.Should().Be(new Money(15m, "EUR"));
            discountEntry.Property(m => m!.Amount).CurrentValue.Should().Be(15m);
            discountEntry.Property(m => m!.Amount).IsModified.Should().BeTrue();
            entry.OriginalValues["Discount"].Should().BeNull();

            feeEntry.IsModified.Should().BeTrue();
            feeEntry.CurrentValue.Should().BeNull();
            entry.OriginalValues["Fee"].Should().Be(new Money(5m, "USD"));

            shippingEntry.Property(s => s.Recipient).IsModified.Should().BeFalse();
            destinationEntry.Property(d => d.City).CurrentValue.Should().Be("Giza");
            destinationEntry.Property(d => d.City).OriginalValue.Should().Be("Cairo");
            destinationEntry.Property(d => d.City).IsModified.Should().BeTrue();
            coordinatesEntry.Property(c => c.Latitude).CurrentValue.Should().Be(29.98);
            coordinatesEntry.Property(c => c.Latitude).OriginalValue.Should().Be(30.04);
            coordinatesEntry.Property(c => c.Latitude).IsModified.Should().BeTrue();
            coordinatesEntry.Property(c => c.Longitude).IsModified.Should().BeFalse();
            alternateEntry.IsModified.Should().BeTrue();
            alternateEntry.CurrentValue.Should().BeNull();
            alternateEntry.Property(a => a!.City).OriginalValue.Should().Be("Alexandria");

            linesEntry.IsModified.Should().BeTrue();
            linesEntry[0].Property(nameof(OrderLine.Quantity)).CurrentValue.Should().Be(10);
            linesEntry[0].Property(nameof(OrderLine.Quantity)).OriginalValue.Should().Be(1);
            linesEntry[0].Property(nameof(OrderLine.Quantity)).IsModified.Should().BeTrue();
            linesEntry[1].State.Should().Be(EntityState.Modified);
            linesEntry[1].Property(nameof(OrderLine.Sku)).CurrentValue.Should().Be("C");
            linesEntry[1].Property(nameof(OrderLine.Sku)).OriginalValue.Should().Be("B");
            linesEntry[2].State.Should().Be(EntityState.Added);
            linesEntry[2].Property(nameof(OrderLine.Sku)).CurrentValue.Should().Be("D");
            ((IList<OrderLine>?)entry.OriginalValues[linesEntry.Metadata])
                .Should()
                .BeEquivalentTo(
                    [new OrderLine { Sku = "A", Quantity = 1 }, new OrderLine { Sku = "B", Quantity = 2 }],
                    options => options.WithStrictOrdering()
                );

            db.ChangeTracker.AcceptAllChanges();
        }

        // when 2: a second save modifies the same tracked entity again based on its in-memory values
        order.Total += new Money(50m, "EUR");
        order.Discount = null;
        order.Fee = new Money(8m, "EUR");
        order.Shipping = new DeliveryInfo
        {
            Recipient = order.Shipping.Recipient,
            Destination = new DeliveryLocation
            {
                City = order.Shipping.Destination.City,
                Coordinates = new Coordinates
                {
                    Latitude = order.Shipping.Destination.Coordinates.Latitude,
                    Longitude = 31.50,
                },
            },
            AlternateDestination = new DeliveryLocation
            {
                City = "Luxor",
                Coordinates = new Coordinates { Latitude = 25.69, Longitude = 32.64 },
            },
        };
        order.Lines[1].Quantity = 7;
        order.Lines.RemoveAt(2);

        var secondSaved = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then 4: second save writes the expected updated values to the database
        secondSaved.Should().Be(1);

        await using var finalScope = harness.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var finalOrder = await finalDb.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId, AbortToken);
        finalOrder.Total.Should().Be(new Money(300m, "EUR"));
        finalOrder.Discount.Should().BeNull();
        finalOrder.Fee.Should().Be(new Money(8m, "EUR"));
        finalOrder.Shipping.Destination.City.Should().Be("Giza");
        finalOrder.Shipping.Destination.Coordinates.Latitude.Should().Be(29.98);
        finalOrder.Shipping.Destination.Coordinates.Longitude.Should().Be(31.50);
        finalOrder.Shipping.AlternateDestination.Should().NotBeNull();
        finalOrder.Shipping.AlternateDestination!.City.Should().Be("Luxor");
        finalOrder
            .Lines.Should()
            .BeEquivalentTo(
                [new OrderLine { Sku = "A", Quantity = 10 }, new OrderLine { Sku = "C", Quantity = 7 }],
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task should_preserve_explicit_modified_flags_and_store_generated_columns_with_complex_values()
    {
        // given
        await using var harness = await Harness.CreateAsync();

        var orderId = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
            seedDb.Orders.Add(
                new ComplexOrder
                {
                    Id = orderId,
                    Label = "lower",
                    Total = new Money(50m, "USD"),
                    UnchangedCost = new Money(10m, "USD"),
                    Shipping = new DeliveryInfo
                    {
                        Recipient = "Bob",
                        Destination = new DeliveryLocation
                        {
                            City = "Cairo",
                            Coordinates = new Coordinates { Latitude = 30.0, Longitude = 31.0 },
                        },
                    },
                    Lines = [new OrderLine { Sku = "X", Quantity = 1 }],
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();

        var order = await db.Orders.SingleAsync(x => x.Id == orderId, AbortToken);
        db.Receipts.Add(new GeneratedReceipt { Reference = "REC-2" });

        // Change scalar label (updates computed column) and explicitly mark unchanged complex property and collection modified.
        order.Label = "updated";
        var entry = db.Entry(order);
        entry.ComplexProperty(e => e.UnchangedCost).IsModified = true;
        entry.ComplexCollection(e => e.Lines).IsModified = true;

        // when
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, AbortToken);

        // then — with acceptAllChangesOnSuccess: false, EF Core keeps the store-generated value in the
        // tracker's CurrentValue until AcceptAllChanges(), and preserves explicit modified flags on complex members.
        entry.Property(e => e.LabelUpper).CurrentValue.Should().Be("UPDATED");
        entry.ComplexProperty(e => e.UnchangedCost).IsModified.Should().BeTrue();
        entry.ComplexProperty(e => e.Total).IsModified.Should().BeFalse();
        entry.ComplexCollection(e => e.Lines).IsModified.Should().BeTrue();

        db.ChangeTracker.AcceptAllChanges();
        order.LabelUpper.Should().Be("UPDATED");
        entry.Property(e => e.LabelUpper).IsModified.Should().BeFalse();
        entry.ComplexProperty(e => e.UnchangedCost).IsModified.Should().BeFalse();
        entry.ComplexCollection(e => e.Lines).IsModified.Should().BeFalse();
    }

    public sealed class ComplexOrder : Entity<Guid>
    {
        public string Label { get; set; } = "";
        public string LabelUpper { get; private set; } = "";
        public Money Total { get; set; } = Money.ZeroUsd;
        public Money UnchangedCost { get; set; } = Money.ZeroUsd;
        public Money? Discount { get; set; }
        public Money? Fee { get; set; }
        public DeliveryInfo Shipping { get; set; } = new();
        public List<OrderLine> Lines { get; set; } = [];
    }

    public sealed class DeliveryInfo
    {
        public string Recipient { get; set; } = "";
        public DeliveryLocation Destination { get; set; } = new();
        public DeliveryLocation? AlternateDestination { get; set; }
    }

    public sealed class DeliveryLocation
    {
        public string City { get; set; } = "";
        public Coordinates Coordinates { get; set; } = new();
    }

    public sealed class Coordinates
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
    }

    public sealed class OrderLine
    {
        public string Sku { get; set; } = "";
        public int Quantity { get; set; }
    }

    public sealed class GeneratedReceipt
    {
        public int Id { get; set; }
        public string Reference { get; set; } = "";
    }

    public sealed class AuditRow
    {
        public long Id { get; set; }
        public string EntityType { get; set; } = "";
        public string EntityId { get; set; } = "";
    }

    public sealed class SnapshotDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<ComplexOrder> Orders => Set<ComplexOrder>();
        public DbSet<GeneratedReceipt> Receipts => Set<GeneratedReceipt>();
        public DbSet<Invoice> Invoices => Set<Invoice>();
        public DbSet<AuditRow> AuditRows => Set<AuditRow>();

        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<ComplexOrder>(b =>
            {
                b.IsAudited();
                b.Property(e => e.Id).ValueGeneratedNever();
                b.Property(e => e.LabelUpper).HasComputedColumnSql("upper(\"Label\")", stored: true);
                b.HasComplexMoney(e => e.Total, amountColumnName: "TotalAmount", codeColumnName: "TotalCurrency");
                b.HasComplexMoney(e => e.UnchangedCost, amountColumnName: "CostAmount", codeColumnName: "CostCurrency");
                b.HasComplexMoney(
                    e => e.Discount,
                    amountColumnName: "DiscountAmount",
                    codeColumnName: "DiscountCurrency",
                    isRequired: false
                );
                b.HasComplexMoney(
                    e => e.Fee,
                    amountColumnName: "FeeAmount",
                    codeColumnName: "FeeCurrency",
                    isRequired: false
                );
                b.ComplexProperty(
                    e => e.Shipping,
                    shipping =>
                    {
                        shipping.ComplexProperty(s => s.Destination, dest => dest.ComplexProperty(d => d.Coordinates));
                        shipping.ComplexProperty(
                            s => s.AlternateDestination,
                            alt => alt.ComplexProperty(d => d.Coordinates)
                        );
                    }
                );
                b.ComplexCollection(e => e.Lines, lines => lines.ToJson());
            });

            modelBuilder.Entity<GeneratedReceipt>(b =>
            {
                b.IsAudited();
                b.Property(e => e.Id).ValueGeneratedOnAdd();
            });

            modelBuilder.Entity<Invoice>(b =>
            {
                b.IsAudited();
                b.Property(e => e.Id).ValueGeneratedNever();
                b.Ignore(e => e.FirstNote);
                b.OwnsOne(e => e.BillTo, address => address.OwnsOne(a => a.Region));
                b.OwnsMany(
                    e => e.Lines,
                    lines =>
                    {
                        lines.Property<Guid>("Id");
                        lines.HasKey("Id");
                    }
                );
                b.HasMany(e => e.Notes).WithOne().HasForeignKey("InvoiceId").IsRequired();
                b.ComplexCollection(e => e.Tags, tags => tags.ToJson());
            });

            modelBuilder.Entity<InvoiceNote>(b =>
            {
                b.Property(e => e.Id).ValueGeneratedNever();
                b.Property<string>("Author");
                b.Property<string>("Revision").IsConcurrencyToken();
            });

            modelBuilder.Entity<AuditRow>(b =>
            {
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).ValueGeneratedOnAdd();
            });
        }
    }

    private sealed class ContextAuditStore : IAuditLogStore
    {
        public bool AddsToSavingContext => true;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            var db = (SnapshotDbContext)savingContext;
            var handles = new List<IAuditLogStoreEntry>(entries.Count);

            foreach (var entry in entries)
            {
                var row = new AuditRow { EntityType = entry.EntityType ?? "", EntityId = entry.EntityId ?? "" };
                db.AuditRows.Add(row);
                handles.Add(new ContextAuditStoreEntry(db.Entry(row)));
            }

            return handles;
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(Save(entries, savingContext));
    }

    private sealed class ContextAuditStoreEntry(EntityEntry<AuditRow> entry) : IAuditLogStoreEntry
    {
        public void DiscardPendingChanges() => entry.State = EntityState.Detached;

        public void ReleaseAfterCommit() => entry.State = EntityState.Detached;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private ServiceProvider _provider = null!;

        public static async Task<Harness> CreateAsync(
            bool writesAuditRows = true,
            Action<DbContextOptionsBuilder>? configure = null
        )
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<AuditLogOptions>(options => options.IsEnabled = true);
            if (writesAuditRows)
            {
                services.AddSingleton<IAuditLogStore, ContextAuditStore>();
            }

            services.AddHeadlessDbContext<SnapshotDbContext>(options =>
            {
                options.UseSqlite(harness._connection);
                configure?.Invoke(options);
            });

            harness._provider = services.BuildServiceProvider();

            await using var initScope = harness._provider.CreateAsyncScope();
            var db = initScope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
            await db.Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public AsyncServiceScope CreateScope() => _provider.CreateAsyncScope();

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
