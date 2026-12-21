// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class LocalizedTextEfTests : TestBase
{
    [Fact]
    public async Task should_translate_localized_value_fallback_queries_and_ordering_on_sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = _CreateContext(connection);
        await db.Database.EnsureCreatedAsync(AbortToken);

        db.Items.AddRange(
            new Product { Id = 1, Name = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee")) },
            new Product { Id = 2, Name = LocalizedText.Create(("ar-EG", "شاي"), ("en", "Tea")) },
            new Product { Id = 3, Name = LocalizedText.Create(("en", "Juice")) },
            new Product { Id = 4, Name = null }
        );
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // PickExpression projection with parent walk (ar-SA -> ar -> en)
        var pickedArSa = await db
            .Items.OrderBy(x => x.Id)
            .Select(LocalizedTextFunctions.PickExpression<Product>(x => x.Name, "ar-SA", "en"))
            .ToListAsync(AbortToken);
        pickedArSa.Should().Equal("قهوة", "Tea", "Juice", null);

        // PickExpression with exact regional match (ar-EG -> ar -> en)
        var pickedArEg = await db
            .Items.OrderBy(x => x.Id)
            .Select(LocalizedTextFunctions.PickExpression<Product>(x => x.Name, "ar-EG", "en"))
            .ToListAsync(AbortToken);
        pickedArEg.Should().Equal("قهوة", "شاي", "Juice", null);

        // OrderByLocalized in SQL
        var orderedEn = await db
            .Items.Where(x => x.Name != null)
            .OrderByLocalized(x => x.Name, "en-US")
            .ThenBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        orderedEn.Should().Equal(1, 3, 2); // Coffee, Juice, Tea

        // WhereHasTranslation
        var hasArEg = await db
            .Items.WhereHasTranslation(x => x.Name, "ar-eg")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        hasArEg.Should().Equal(2);

        // WhereLocalizedEquals
        var exactTea = await db
            .Items.WhereLocalizedEquals(x => x.Name, "ar-EG", "شاي", "en")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        exactTea.Should().Equal(2);

        // WhereLocalizedContains with LIKE wildcard escaping & empty-term guard
        var containsCoff = await db
            .Items.WhereLocalizedContains(x => x.Name, "en-GB", "coff")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        containsCoff.Should().Equal(1);

        var blankTerm = await db.Items.WhereLocalizedContains(x => x.Name, "en", "   ").ToListAsync(AbortToken);
        blankTerm.Should().BeEmpty();
    }

    [Fact]
    public async Task should_sync_localized_search_columns_on_add_and_modify_and_filter_across_languages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = _CreateContext(connection);
        await db.Database.EnsureCreatedAsync(AbortToken);

        var product = new Product
        {
            Id = 1,
            Name = LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo")),
            Description = LocalizedText.Create(("en", "100% Arabic_Coffee")),
        };
        db.Items.Add(product);
        await db.SaveChangesAsync(AbortToken);

        product.NameSearch.Should().Be("القاهرة Cairo");
        db.Entry(product).Property<string?>("DescriptionSearch").CurrentValue.Should().Be("100% Arabic_Coffee");

        db.ChangeTracker.Clear();

        // Search in Arabic and English
        var byArabic = await db
            .Items.WhereLocalizedSearchContains(x => x.NameSearch, "القاهرة")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        byArabic.Should().Equal(1);

        var byEnglish = await db
            .Items.WhereLocalizedSearchContains(x => x.NameSearch, "CAIRO")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        byEnglish.Should().Equal(1);

        // Wildcard characters in term are escaped literally
        var byPercent = await db
            .Items.WhereLocalizedSearchContains(x => EF.Property<string?>(x, "DescriptionSearch"), "100%")
            .Select(x => x.Id)
            .ToListAsync(AbortToken);
        byPercent.Should().Equal(1);

        var notWildcard = await db.Items.WhereLocalizedSearchContains(x => x.NameSearch, "%").ToListAsync(AbortToken);
        notWildcard.Should().BeEmpty();

        // Empty search term returns zero rows
        var emptySearch = await db.Items.WhereLocalizedSearchContains(x => x.NameSearch, "   ").ToListAsync(AbortToken);
        emptySearch.Should().BeEmpty();

        // Update source and verify search column syncs
        var loaded = await db.Items.SingleAsync(AbortToken);
        loaded.Name = loaded.Name!.With("fr", "Le Caire");
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        var reloaded = await db.Items.SingleAsync(AbortToken);
        reloaded.NameSearch.Should().Be("القاهرة Cairo Le Caire");
    }

    [Fact]
    public void should_throw_when_localized_value_is_called_outside_an_ef_query()
    {
        var act = () => LocalizedTextFunctions.Value(LocalizedText.FromSingle("en", "Coffee"), "en");

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_set_jsonb_column_type_for_postgresql_provider_only()
    {
        using var pgContext = new PostgreSqlConventionDbContext(
            new DbContextOptionsBuilder<PostgreSqlConventionDbContext>().UseSqlite("Data Source=:memory:").Options
        );
        using var sqlServerContext = new SqlServerConventionDbContext(
            new DbContextOptionsBuilder<SqlServerConventionDbContext>().UseSqlite("Data Source=:memory:").Options
        );

        var pgProp = pgContext.Model.FindEntityType(typeof(Product))!.FindProperty(nameof(Product.Name))!;
        var sqlProp = sqlServerContext.Model.FindEntityType(typeof(Product))!.FindProperty(nameof(Product.Name))!;

        pgProp.GetColumnType().Should().Be("jsonb");
        sqlProp.GetColumnType().Should().NotBe("jsonb");
    }

    [Fact]
    public async Task should_parameterize_localized_filters_and_match_unicode_on_sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        await using (var db = _CreateContext(connection))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            db.Items.Add(new Product { Id = 1, Name = LocalizedText.Create(("fr", "Café Paris"), ("en", "Coffee")) });
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var db = _CreateContext(connection))
        {
            // Distinct search values produce identical parameterized SQL (no plan-cache bloat).
            var eqSql1 = db.Items.WhereLocalizedEquals(x => x.Name, "en", "Alpha").ToQueryString();
            var eqSql2 = db.Items.WhereLocalizedEquals(x => x.Name, "en", "Beta").ToQueryString();
            eqSql1.Should().Contain("@");
            eqSql1.Split('\n')[^1].Should().Be(eqSql2.Split('\n')[^1]);

            var likeSql1 = db.Items.WhereLocalizedContains(x => x.Name, "en", "Alpha").ToQueryString();
            var likeSql2 = db.Items.WhereLocalizedContains(x => x.Name, "en", "Beta").ToQueryString();
            likeSql1.Split('\n')[^1].Should().Be(likeSql2.Split('\n')[^1]);

            // Exact-case non-ASCII text matches on SQLite because both sides use SQL LOWER() symmetrically.
            var found = await db
                .Items.WhereLocalizedContains(x => x.Name, "fr", "Café")
                .Select(x => x.Id)
                .ToListAsync(AbortToken);
            found.Should().Equal(1);
        }
    }

    [Fact]
    public async Task should_sync_localized_search_for_inherited_entities_and_detached_null_updates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        await using (var db = _CreateContext(connection))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            db.SpecialItems.Add(
                new SpecialProduct
                {
                    Id = 10,
                    Name = LocalizedText.Create(("en", "Espresso"), ("ar", "إسبريسو")),
                    Tag = "hot",
                }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var db = _CreateContext(connection))
        {
            var loaded = await db.SpecialItems.SingleAsync(x => x.Id == 10, AbortToken);
            loaded.NameSearch.Should().Be("إسبريسو Espresso");
        }

        // Detached partial update clearing Name to null must also clear NameSearch in the database.
        await using (var db = _CreateContext(connection))
        {
            var stub = new SpecialProduct
            {
                Id = 10,
                Name = null,
                NameSearch = null,
                Tag = "hot",
            };
            db.Attach(stub);
            db.Entry(stub).Property(x => x.Name).IsModified = true;
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var db = _CreateContext(connection))
        {
            var cleared = await db.SpecialItems.SingleAsync(x => x.Id == 10, AbortToken);
            cleared.Name.Should().BeNull();
            cleared.NameSearch.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_support_plain_dbcontext_has_headless_localized_text_and_complex_properties()
    {
        // Plain DbContext using HasHeadlessLocalizedText on PostgreSQL maps both entity and complex properties to jsonb.
        var pgOptions = new DbContextOptionsBuilder<PlainModelBuilderPgDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using (var pgDb = new PlainModelBuilderPgDbContext(pgOptions))
        {
            var entity = pgDb.Model.FindEntityType(typeof(CatalogEntry))!;
            entity.FindProperty(nameof(CatalogEntry.Title))!.GetColumnType().Should().Be("jsonb");
            entity.FindProperty(nameof(CatalogEntry.ExplicitText))!.GetColumnType().Should().Be("text");

            var complexProp = entity.FindComplexProperty(nameof(CatalogEntry.Seo))!;
            complexProp.ComplexType.FindProperty(nameof(SeoMetadata.Summary))!.GetColumnType().Should().Be("jsonb");
        }

        // Plain DbContext using AddHeadlessLocalizedText in ConfigureConventions works regardless of registration order.
        var convPgOptions = new DbContextOptionsBuilder<AddLocalizedTextPgDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using (var convPgDb = new AddLocalizedTextPgDbContext(convPgOptions))
        {
            var entity = convPgDb.Model.FindEntityType(typeof(CatalogEntry))!;
            entity.FindProperty(nameof(CatalogEntry.Title))!.GetColumnType().Should().Be("jsonb");
            entity
                .FindComplexProperty(nameof(CatalogEntry.Seo))!
                .ComplexType.FindProperty(nameof(SeoMetadata.Summary))!
                .GetColumnType()
                .Should()
                .Be("jsonb");
        }

        // Plain DbContext using HasHeadlessLocalizedText on SQLite executes LocalizedTextFunctions.Value with a
        // bounded non-Unicode culture column without leaking its type mapping onto the extracted value.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var sqliteOptions = new DbContextOptionsBuilder<PlainModelBuilderSqliteDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var db = new PlainModelBuilderSqliteDbContext(sqliteOptions))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            db.Entries.Add(
                new BoundedCultureEntry
                {
                    Id = 1,
                    PreferredCulture = "ar",
                    Title = LocalizedText.Create(("ar", "مرحباً بالعالم الطويل جداً")),
                }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var db = new PlainModelBuilderSqliteDbContext(sqliteOptions))
        {
            var extracted = await db
                .Entries.Where(x =>
                    LocalizedTextFunctions.Value(x.Title, x.PreferredCulture) == "مرحباً بالعالم الطويل جداً"
                )
                .Select(x => LocalizedTextFunctions.Value(x.Title, x.PreferredCulture))
                .SingleAsync(AbortToken);
            extracted.Should().Be("مرحباً بالعالم الطويل جداً");
        }
    }

    private static ProductDbContext _CreateContext(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<ProductDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new LocalizedSearchSaveChangesInterceptor())
            .Options;

        return new ProductDbContext(options);
    }

    private sealed class ProductDbContext(DbContextOptions<ProductDbContext> options) : DbContext(options)
    {
        public DbSet<Product> Items => Set<Product>();

        public DbSet<SpecialProduct> SpecialItems => Set<SpecialProduct>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings();
            configurationBuilder.Conventions.Add(_ => new HeadlessLocalizedTextModelConvention(Database.ProviderName));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasLocalizedSearchColumn(x => x.Name, x => x.NameSearch);
                entity.HasLocalizedSearchColumn(x => x.Description, "DescriptionSearch");
            });

            modelBuilder.Entity<SpecialProduct>().HasBaseType<Product>();
        }
    }

    private sealed class PlainModelBuilderPgDbContext(DbContextOptions<PlainModelBuilderPgDbContext> options)
        : DbContext(options)
    {
        public DbSet<CatalogEntry> Entries => Set<CatalogEntry>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.Properties<LocalizedText>().HaveConversion<LocalizedTextValueConverter>();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CatalogEntry>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ExplicitText).HasColumnType("text");
                entity.ComplexProperty(x => x.Seo);
            });

            modelBuilder.HasHeadlessLocalizedText(HeadlessLocalizedTextModelBuilderExtensions.PostgreSqlProviderName);
        }
    }

    private sealed class AddLocalizedTextPgDbContext(DbContextOptions<AddLocalizedTextPgDbContext> options)
        : DbContext(options)
    {
        public DbSet<CatalogEntry> Entries => Set<CatalogEntry>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddHeadlessLocalizedText(
                HeadlessLocalizedTextModelBuilderExtensions.PostgreSqlProviderName
            );
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CatalogEntry>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.ComplexProperty(x => x.Seo);
            });
        }
    }

    private sealed class PlainModelBuilderSqliteDbContext(DbContextOptions<PlainModelBuilderSqliteDbContext> options)
        : DbContext(options)
    {
        public DbSet<BoundedCultureEntry> Entries => Set<BoundedCultureEntry>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.Properties<LocalizedText>().HaveConversion<LocalizedTextValueConverter>();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<BoundedCultureEntry>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.PreferredCulture).HasMaxLength(10).IsUnicode(false);
            });

            modelBuilder.HasHeadlessLocalizedText(Database.ProviderName);
        }
    }

    private sealed class PostgreSqlConventionDbContext(DbContextOptions<PostgreSqlConventionDbContext> options)
        : DbContext(options)
    {
        public DbSet<Product> Items => Set<Product>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings();
            configurationBuilder.Conventions.Add(_ => new HeadlessLocalizedTextModelConvention(
                HeadlessLocalizedTextModelBuilderExtensions.PostgreSqlProviderName
            ));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>().HasKey(x => x.Id);
        }
    }

    private sealed class SqlServerConventionDbContext(DbContextOptions<SqlServerConventionDbContext> options)
        : DbContext(options)
    {
        public DbSet<Product> Items => Set<Product>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings();
            configurationBuilder.Conventions.Add(_ => new HeadlessLocalizedTextModelConvention(
                HeadlessLocalizedTextModelBuilderExtensions.SqlServerProviderName
            ));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>().HasKey(x => x.Id);
        }
    }

    private class Product
    {
        public int Id { get; init; }

        public LocalizedText? Name { get; set; }

        public string? NameSearch { get; set; }

        public LocalizedText? Description { get; set; }
    }

    private sealed class SpecialProduct : Product
    {
        public string? Tag { get; set; }
    }

    private sealed class CatalogEntry
    {
        public int Id { get; init; }

        public LocalizedText? Title { get; set; }

        public LocalizedText? ExplicitText { get; set; }

        public SeoMetadata Seo { get; set; } = new();
    }

    private sealed class SeoMetadata
    {
        public LocalizedText? Summary { get; set; }
    }

    private sealed class BoundedCultureEntry
    {
        public int Id { get; init; }

        public required string PreferredCulture { get; set; }

        public LocalizedText? Title { get; set; }
    }
}
