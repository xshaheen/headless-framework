// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class ModelBuildingConventionsTests : TestBase
{
    [Fact]
    public void should_apply_money_and_phone_complex_property_storage_contracts()
    {
        using var context = new ComplexValueDbContext(
            new DbContextOptionsBuilder<ComplexValueDbContext>().UseSqlite("Data Source=:memory:").Options
        );

        var entityType = context.Model.FindEntityType(typeof(ComplexValueRow));
        var price = entityType!.FindComplexProperty(nameof(ComplexValueRow.Price));
        var alternatePrice = entityType.FindComplexProperty(nameof(ComplexValueRow.AlternatePrice));
        var phone = entityType.FindComplexProperty(nameof(ComplexValueRow.Phone));
        var alternatePhone = entityType.FindComplexProperty(nameof(ComplexValueRow.AlternatePhone));

        price.Should().NotBeNull();
        price!.ComplexType.FindProperty(nameof(Money.Amount))!.GetPrecision().Should().Be(32);
        price.ComplexType.FindProperty(nameof(Money.Amount))!.GetScale().Should().Be(10);
        price.ComplexType.FindProperty(nameof(Money.Amount))!.GetColumnName().Should().Be("PriceAmount");
        price.ComplexType.FindProperty(nameof(Money.CurrencyCode))!.GetColumnName().Should().Be("PriceCurrency");
        price.ComplexType.FindProperty(nameof(Money.CurrencyCode))!.GetMaxLength().Should().Be(4);
        alternatePrice.Should().NotBeNull();
        phone.Should().NotBeNull();
        phone!.ComplexType.FindProperty(nameof(PhoneNumber.CountryCode))!.GetColumnName().Should().Be("DialCode");
        phone.ComplexType.FindProperty(nameof(PhoneNumber.Number))!.GetColumnName().Should().Be("Subscriber");
        phone
            .ComplexType.FindProperty(nameof(PhoneNumber.Number))!
            .GetMaxLength()
            .Should()
            .Be(PhoneNumberConstants.Numbers.MaxLength);
        alternatePrice.Should().NotBeNull();
        alternatePrice!.ComplexType.FindProperty(nameof(Money.Amount))!.GetPrecision().Should().Be(32);
        alternatePrice.ComplexType.FindProperty(nameof(Money.Amount))!.GetScale().Should().Be(10);
        alternatePrice.ComplexType.FindProperty(nameof(Money.Amount))!.GetColumnName().Should().Be("Amount");
        alternatePrice.ComplexType.FindProperty(nameof(Money.CurrencyCode))!.GetColumnName().Should().Be("Currency");
        alternatePrice.ComplexType.FindProperty(nameof(Money.CurrencyCode))!.GetMaxLength().Should().Be(3);
        alternatePhone.Should().NotBeNull();
        alternatePhone!
            .ComplexType.FindProperty(nameof(PhoneNumber.CountryCode))!
            .GetColumnName()
            .Should()
            .Be("PhoneCountryCode");
        alternatePhone
            .ComplexType.FindProperty(nameof(PhoneNumber.CountryCode))!
            .GetMaxLength()
            .Should()
            .Be(PhoneNumberConstants.Codes.MaxLength);
        alternatePhone.ComplexType.FindProperty(nameof(PhoneNumber.Number))!.GetColumnName().Should().Be("PhoneNumber");
        alternatePhone
            .ComplexType.FindProperty(nameof(PhoneNumber.Number))!
            .GetMaxLength()
            .Should()
            .Be(PhoneNumberConstants.Numbers.MaxLength);
    }

    [Fact]
    public void should_take_the_nullability_of_money_and_phone_columns_from_the_flag_or_the_property()
    {
        using var context = new OptionalComplexValueDbContext(
            new DbContextOptionsBuilder<OptionalComplexValueDbContext>().UseSqlite("Data Source=:memory:").Options
        );
        var properties = context.Model.FindEntityType(typeof(OptionalComplexValueRow))!.GetComplexProperties().ToList();

        properties
            .Where(static property => property.IsNullable)
            .Select(static property => property.Name)
            .Should()
            .BeEquivalentTo([
                nameof(OptionalComplexValueRow.Discount),
                nameof(OptionalComplexValueRow.NamedDiscount),
                nameof(OptionalComplexValueRow.Refund),
                nameof(OptionalComplexValueRow.Mobile),
                nameof(OptionalComplexValueRow.NamedMobile),
                nameof(OptionalComplexValueRow.Fax),
            ]);
        properties
            .Where(static property => !property.IsNullable)
            .Select(static property => property.Name)
            .Should()
            .BeEquivalentTo([nameof(OptionalComplexValueRow.Total), nameof(OptionalComplexValueRow.Office)]);
        properties
            .Should()
            .OnlyContain(static property =>
                property.ComplexType.GetProperties().All(column => column.IsColumnNullable() == property.IsNullable)
            );
    }

    [Fact]
    public async Task should_round_trip_a_missing_money_or_phone_mapped_as_optional()
    {
        // given - a row that sets only the required values
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var context = new OptionalComplexValueDbContext(
            new DbContextOptionsBuilder<OptionalComplexValueDbContext>().UseSqlite(connection).Options
        );
        await context.Database.EnsureCreatedAsync(AbortToken);
        context.Add(
            new OptionalComplexValueRow
            {
                Id = 1,
                Total = new Money(10, "USD"),
                Office = new PhoneNumber(20, "1001"),
            }
        );
        await context.SaveChangesAsync(AbortToken);
        context.ChangeTracker.Clear();

        // then - the optional values read back as null
        var stored = await context.Set<OptionalComplexValueRow>().SingleAsync(AbortToken);
        stored.Discount.Should().BeNull();
        stored.NamedDiscount.Should().BeNull();
        stored.Mobile.Should().BeNull();
        stored.NamedMobile.Should().BeNull();

        // when - they are set later
        stored.Discount = new Money(2.5m, "USD");
        stored.NamedMobile = new PhoneNumber(20, "1002");
        await context.SaveChangesAsync(AbortToken);
        context.ChangeTracker.Clear();

        // then - only those two hold a value
        stored = await context.Set<OptionalComplexValueRow>().SingleAsync(AbortToken);
        stored.Discount.Should().Be(new Money(2.5m, "USD"));
        stored.NamedDiscount.Should().BeNull();
        stored.Mobile.Should().BeNull();
        stored.NamedMobile.Should().Be(new PhoneNumber(20, "1002"));
    }

    [Fact]
    public async Task should_apply_query_filters_for_generic_and_untyped_builders()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var context = new FilterDbContext(
            new DbContextOptionsBuilder<FilterDbContext>().UseSqlite(connection).Options
        );
        await context.Database.EnsureCreatedAsync(AbortToken);
        object[] rows =
        [
            new GenericFilterRow { Id = 1, IsVisible = true },
            new GenericFilterRow { Id = 2, IsVisible = false },
            new GenericFilterRow { Id = 3, IsVisible = true },
            new UntypedFilterRow { Id = 1, IsActive = true },
            new UntypedFilterRow { Id = 2, IsActive = true },
            new UntypedFilterRow { Id = 3, IsActive = false },
        ];
        await context.AddRangeAsync(rows, AbortToken);
        await context.SaveChangesAsync(AbortToken);

        var genericIds = await context.GenericRows.Select(static row => row.Id).ToListAsync(AbortToken);
        var untypedIds = await context.UntypedRows.Select(static row => row.Id).ToListAsync(AbortToken);

        genericIds.Should().BeEquivalentTo([1, 3]);
        untypedIds.Should().BeEquivalentTo([1, 2]);
    }

    [Fact]
    public async Task should_combine_existing_and_added_query_filters_with_and()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var context = new CombinedFilterDbContext(
            new DbContextOptionsBuilder<CombinedFilterDbContext>().UseSqlite(connection).Options
        );
        await context.Database.EnsureCreatedAsync(AbortToken);
        object[] rows =
        [
            new CombinedGenericFilterRow
            {
                Id = 1,
                IsVisible = true,
                IsActive = true,
            },
            new CombinedGenericFilterRow
            {
                Id = 2,
                IsVisible = false,
                IsActive = true,
            },
            new CombinedGenericFilterRow
            {
                Id = 3,
                IsVisible = true,
                IsActive = false,
            },
            new CombinedGenericFilterRow
            {
                Id = 4,
                IsVisible = false,
                IsActive = false,
            },
            new CombinedUntypedFilterRow
            {
                Id = 1,
                IsVisible = true,
                IsActive = true,
            },
            new CombinedUntypedFilterRow
            {
                Id = 2,
                IsVisible = false,
                IsActive = true,
            },
            new CombinedUntypedFilterRow
            {
                Id = 3,
                IsVisible = true,
                IsActive = false,
            },
            new CombinedUntypedFilterRow
            {
                Id = 4,
                IsVisible = false,
                IsActive = false,
            },
        ];
        await context.AddRangeAsync(rows, AbortToken);
        await context.SaveChangesAsync(AbortToken);

        var genericIds = await context.GenericRows.Select(static row => row.Id).ToListAsync(AbortToken);
        var untypedIds = await context.UntypedRows.Select(static row => row.Id).ToListAsync(AbortToken);

        genericIds.Should().Equal(1);
        untypedIds.Should().Equal(1);
    }

    [Fact]
    public void should_apply_only_matching_entity_configurations_from_an_assembly()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var context = new AssemblyConfigurationDbContext(
            services,
            new DbContextOptionsBuilder<AssemblyConfigurationDbContext>().UseSqlite("Data Source=:memory:").Options
        );

        var property = context.Model.FindEntityType(typeof(AssemblyConfiguredRow))!.FindProperty("Name");

        property!.GetMaxLength().Should().Be(37);
        context.Model.FindEntityType(typeof(ExcludedAssemblyRow)).Should().BeNull();
    }

    [Fact]
    public void should_apply_entity_configurations_that_use_constructor_injection()
    {
        using var services = new ServiceCollection().AddSingleton(new ConfiguredNameLength(53)).BuildServiceProvider();
        using var context = new InjectedAssemblyConfigurationDbContext(
            services,
            new DbContextOptionsBuilder<InjectedAssemblyConfigurationDbContext>()
                .UseSqlite("Data Source=:memory:")
                .Options
        );

        var entityType = context.Model.FindEntityType(typeof(InjectedAssemblyRow));

        entityType.Should().NotBeNull();
        entityType!.FindProperty(nameof(InjectedAssemblyRow.Name))!.GetMaxLength().Should().Be(53);
    }

    [Fact]
    public void should_apply_building_block_converters_and_relational_facets_by_convention()
    {
        using var context = new PrimitiveConventionDbContext(
            new DbContextOptionsBuilder<PrimitiveConventionDbContext>().UseSqlite("Data Source=:memory:").Options
        );
        var entityType = context.Model.FindEntityType(typeof(PrimitiveConventionRow));

        var amount = entityType!.FindProperty(nameof(PrimitiveConventionRow.Amount));
        var accountId = entityType.FindProperty(nameof(PrimitiveConventionRow.AccountId));
        var state = entityType.FindProperty(nameof(PrimitiveConventionRow.State));
        var names = entityType.FindProperty(nameof(PrimitiveConventionRow.Names));

        amount!.GetPrecision().Should().Be(32);
        amount.GetScale().Should().Be(10);
        amount.GetTypeMapping().Converter.Should().BeOfType<MoneyAmountValueConverter>();
        accountId!.GetTypeMapping().Converter.Should().BeOfType<AccountIdValueConverter>();
        state!.GetMaxLength().Should().Be(Headless.Domain.DomainConstants.EnumMaxLength);
        state.GetTypeMapping().Converter!.ProviderClrType.Should().Be<string>();
        names!.GetTypeMapping().Converter.Should().BeOfType<LocalizedTextValueConverter>();
    }

    [Fact]
    public async Task should_save_in_place_mutations_of_json_backed_building_block_values()
    {
        // given - a persisted row whose JSON-backed values are still tracked
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var context = new PrimitiveConventionDbContext(
            new DbContextOptionsBuilder<PrimitiveConventionDbContext>().UseSqlite(connection).Options
        );
        await context.Database.EnsureCreatedAsync(AbortToken);
        var row = new PrimitiveConventionRow
        {
            Id = 1,
            Amount = MoneyAmount.Zero,
            AccountId = new AccountId("account-1"),
            Attachment = _CreateFile(),
            Names = LocalizedText.FromSingle("en", "Book"),
        };
        context.Rows.Add(row);
        await context.SaveChangesAsync(AbortToken);

        // when - nested mutable members are changed in place and immutable LocalizedText is updated
        row.Attachment!.Metadata!["checksum"] = "abc";
        row.Names = row.Names!.With("en", "Novel");
        context.ChangeTracker.DetectChanges();
        var entry = context.Entry(row);

        // then - both columns are detected as modified and reach the database
        entry.Property(static x => x.Attachment).IsModified.Should().BeTrue();
        entry.Property(static x => x.Names).IsModified.Should().BeTrue();

        await context.SaveChangesAsync(AbortToken);
        context.ChangeTracker.Clear();
        var stored = await context.Rows.SingleAsync(AbortToken);

        stored.Attachment!.Metadata.Should().ContainKey("checksum");
        stored.Names!["en"].Should().Be("Novel");
    }

    [Fact]
    public async Task should_leave_unchanged_json_backed_building_block_values_unmodified()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var context = new PrimitiveConventionDbContext(
            new DbContextOptionsBuilder<PrimitiveConventionDbContext>().UseSqlite(connection).Options
        );
        await context.Database.EnsureCreatedAsync(AbortToken);
        var row = new PrimitiveConventionRow
        {
            Id = 1,
            Amount = MoneyAmount.Zero,
            AccountId = new AccountId("account-1"),
            Attachment = _CreateFile(),
            Names = LocalizedText.FromSingle("en", "Book"),
        };
        context.Rows.Add(row);
        await context.SaveChangesAsync(AbortToken);

        context.ChangeTracker.DetectChanges();

        context.Entry(row).State.Should().Be(EntityState.Unchanged);
    }

    private static StoredFile _CreateFile()
    {
        return new StoredFile
        {
            Id = "file-1",
            DisplayName = "report.pdf",
            SavedName = "file-1.pdf",
            Url = "https://example.test/file-1.pdf",
            Container = ["reports"],
            ContentType = "application/pdf",
            UploadedAt = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Length = 42,
            Private = false,
            Metadata = new(StringComparer.Ordinal) { ["pages"] = 3 },
        };
    }

    private sealed class ComplexValueDbContext(DbContextOptions<ComplexValueDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<ComplexValueRow>();
            entity.HasKey(static row => row.Id);
            entity.HasComplexMoney(
                static row => row.Price,
                amountColumnName: "PriceAmount",
                codeColumnName: "PriceCurrency",
                codeMaxLength: 4
            );
            entity.HasComplexMoney(nameof(ComplexValueRow.AlternatePrice));
            entity.HasComplexPhoneNumber(
                static row => row.Phone,
                codeColumnName: "DialCode",
                phoneColumnName: "Subscriber"
            );
            entity.HasComplexPhoneNumber(nameof(ComplexValueRow.AlternatePhone));
        }
    }

    private sealed class ComplexValueRow
    {
        public int Id { get; init; }

        public required Money Price { get; init; }

        public required Money AlternatePrice { get; init; }

        public required PhoneNumber Phone { get; init; }

        public required PhoneNumber AlternatePhone { get; init; }
    }

    private sealed class OptionalComplexValueDbContext(DbContextOptions<OptionalComplexValueDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<OptionalComplexValueRow>();
            entity.HasComplexMoney(static row => row.Discount, "DiscountAmount", "DiscountCurrency", isRequired: false);
            entity.HasComplexMoney(
                nameof(OptionalComplexValueRow.NamedDiscount),
                "NamedDiscountAmount",
                "NamedDiscountCurrency",
                isRequired: false
            );
            entity.HasComplexMoney(static row => row.Refund, "RefundAmount", "RefundCurrency");
            entity.HasComplexMoney(static row => row.Total, "TotalAmount", "TotalCurrency", isRequired: true);
            entity.HasComplexPhoneNumber(static row => row.Mobile, isRequired: false, "MobileCode", "MobileNumber");
            entity.HasComplexPhoneNumber(
                nameof(OptionalComplexValueRow.NamedMobile),
                isRequired: false,
                "NamedMobileCode",
                "NamedMobileNumber"
            );
            entity.HasComplexPhoneNumber(
                static row => row.Fax,
                codeColumnName: "FaxCode",
                phoneColumnName: "FaxNumber"
            );
            entity.HasComplexPhoneNumber(static row => row.Office, isRequired: true, "OfficeCode", "OfficeNumber");
        }
    }

    private sealed class OptionalComplexValueRow
    {
        public int Id { get; init; }

        public Money? Discount { get; set; }

        public Money? NamedDiscount { get; set; }

        public Money? Refund { get; set; }

        public Money? Total { get; set; }

        public PhoneNumber? Mobile { get; set; }

        public PhoneNumber? NamedMobile { get; set; }

        public PhoneNumber? Fax { get; set; }

        public PhoneNumber? Office { get; set; }
    }

    private sealed class FilterDbContext(DbContextOptions<FilterDbContext> options) : DbContext(options)
    {
        public DbSet<GenericFilterRow> GenericRows => Set<GenericFilterRow>();

        public DbSet<UntypedFilterRow> UntypedRows => Set<UntypedFilterRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var generic = modelBuilder.Entity<GenericFilterRow>();
            generic.AndHasQueryFilter(static row => row.IsVisible);

            var untyped = modelBuilder.Entity<UntypedFilterRow>();
            ((EntityTypeBuilder)untyped).AndHasQueryFilter<UntypedFilterRow>(static row => row.IsActive);
        }
    }

    private sealed class GenericFilterRow
    {
        public int Id { get; init; }

        public bool IsVisible { get; init; }
    }

    private sealed class UntypedFilterRow
    {
        public int Id { get; init; }

        public bool IsActive { get; init; }
    }

    private sealed class CombinedFilterDbContext(DbContextOptions<CombinedFilterDbContext> options) : DbContext(options)
    {
        public DbSet<CombinedGenericFilterRow> GenericRows => Set<CombinedGenericFilterRow>();

        public DbSet<CombinedUntypedFilterRow> UntypedRows => Set<CombinedUntypedFilterRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var generic = modelBuilder.Entity<CombinedGenericFilterRow>();
            generic.HasQueryFilter(static row => row.IsVisible);
            generic.AndHasQueryFilter(static row => row.IsActive);

            var untyped = modelBuilder.Entity<CombinedUntypedFilterRow>();
            ((EntityTypeBuilder)untyped).AndHasQueryFilter<CombinedUntypedFilterRow>(static row => row.IsVisible);
            ((EntityTypeBuilder)untyped).AndHasQueryFilter<CombinedUntypedFilterRow>(static row => row.IsActive);
        }
    }

    private sealed class CombinedGenericFilterRow
    {
        public int Id { get; init; }

        public bool IsVisible { get; init; }

        public bool IsActive { get; init; }
    }

    private sealed class CombinedUntypedFilterRow
    {
        public int Id { get; init; }

        public bool IsVisible { get; init; }

        public bool IsActive { get; init; }
    }

    private sealed class InjectedAssemblyConfigurationDbContext(
        IServiceProvider serviceProvider,
        DbContextOptions<InjectedAssemblyConfigurationDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfigurationsFromAssembly(
                typeof(ModelBuildingConventionsTests).Assembly,
                serviceProvider,
                static type => type == typeof(InjectedAssemblyRowConfiguration)
            );
        }
    }

    public sealed record ConfiguredNameLength(int Value);

    public sealed class InjectedAssemblyRowConfiguration(ConfiguredNameLength nameLength)
        : IEntityTypeConfiguration<InjectedAssemblyRow>
    {
        public void Configure(EntityTypeBuilder<InjectedAssemblyRow> builder)
        {
            builder.Property(static row => row.Name).HasMaxLength(nameLength.Value);
        }
    }

    public sealed class InjectedAssemblyRow
    {
        public int Id { get; init; }

        public required string Name { get; init; }
    }

    private sealed class AssemblyConfigurationDbContext(
        IServiceProvider serviceProvider,
        DbContextOptions<AssemblyConfigurationDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfigurationsFromAssembly(
                typeof(ModelBuildingConventionsTests).Assembly,
                serviceProvider,
                static type => type == typeof(AssemblyConfiguredRowConfiguration)
            );
        }
    }

    public sealed class AssemblyConfiguredRowConfiguration : IEntityTypeConfiguration<AssemblyConfiguredRow>
    {
        public void Configure(EntityTypeBuilder<AssemblyConfiguredRow> builder)
        {
            builder.Property(static row => row.Name).HasMaxLength(37);
        }
    }

    public sealed class AssemblyConfiguredRow
    {
        public int Id { get; init; }

        public required string Name { get; init; }
    }

    public sealed class ExcludedAssemblyRowConfiguration : IEntityTypeConfiguration<ExcludedAssemblyRow>
    {
        public void Configure(EntityTypeBuilder<ExcludedAssemblyRow> builder)
        {
            builder.Property(static row => row.Name).HasMaxLength(99);
        }
    }

    public sealed class ExcludedAssemblyRow
    {
        public int Id { get; init; }

        public required string Name { get; init; }
    }

    private sealed class PrimitiveConventionDbContext(DbContextOptions<PrimitiveConventionDbContext> options)
        : DbContext(options)
    {
        public DbSet<PrimitiveConventionRow> Rows => Set<PrimitiveConventionRow>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings();
        }
    }

    private sealed class PrimitiveConventionRow
    {
        public int Id { get; init; }

        public MoneyAmount Amount { get; init; }

        public required AccountId AccountId { get; init; }

        public PrimitiveState State { get; init; }

        public StoredFile? Attachment { get; init; }

        public LocalizedText? Names { get; set; }
    }

    private enum PrimitiveState
    {
        Unknown = 0,
        Active = 1,
    }
}
