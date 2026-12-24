// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Tests;

/// <summary>
/// Shared EF Core conformance suite proving <see cref="LocalizedText"/> storage, provider-specific JSON column
/// types, SQL fallback queries, and save-synced cross-language search through <see cref="HeadlessDbContext"/> across
/// PostgreSQL, SQL Server, and SQLite.
/// </summary>
public abstract class LocalizedTextConformanceTestBase<TDbContext> : TestBase
    where TDbContext : LocalizedTextConformanceDbContext
{
    protected abstract string ExpectedColumnStoreType { get; }

    protected abstract Task<IServiceProvider> CreateServicesAsync(CancellationToken cancellationToken);

    [Fact]
    public async Task should_persist_query_order_and_search_localized_text_on_real_database()
    {
        var services = await CreateServicesAsync(AbortToken);

        await using var provider = services as IAsyncDisposable;

        // 1. Seed through HeadlessDbContext (verifies built-in save-pipeline search sync + JSON round-trip)
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
            await db.Database.EnsureCreatedAsync(AbortToken);

            var nameColumn = db
                .Model.FindEntityType(typeof(LocalizedProduct))!
                .FindProperty(nameof(LocalizedProduct.Name))!;
            nameColumn.GetColumnType().Should().BeEquivalentTo(ExpectedColumnStoreType);

            db.Products.AddRange(
                new LocalizedProduct
                {
                    Id = Guid.NewGuid(),
                    Code = "cairo",
                    Name = LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo")),
                    Notes = LocalizedText.Create(("en", "100% Nile_City")),
                },
                new LocalizedProduct
                {
                    Id = Guid.NewGuid(),
                    Code = "alex",
                    Name = LocalizedText.Create(("ar-EG", "إسكندرية"), ("en", "Alexandria")),
                    Notes = LocalizedText.Empty,
                },
                new LocalizedProduct
                {
                    Id = Guid.NewGuid(),
                    Code = "giza",
                    Name = LocalizedText.Create(("en", "Giza")),
                    Notes = null,
                },
                new LocalizedProduct
                {
                    Id = Guid.NewGuid(),
                    Code = "empty",
                    Name = null,
                    Notes = null,
                }
            );

            await db.SaveChangesAsync(AbortToken);
        }

        // 2. Verify reload, explicit-culture SQL fallback ignoring ambient culture, sorting, filtering, and search
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TDbContext>();

            // Reload preserves exact translations, Empty, and null
            var loaded = await db.Products.OrderBy(x => x.Code).ToListAsync(AbortToken);
            var cairo = loaded.Single(x => string.Equals(x.Code, "cairo", StringComparison.Ordinal));
            var alex = loaded.Single(x => string.Equals(x.Code, "alex", StringComparison.Ordinal));
            var giza = loaded.Single(x => string.Equals(x.Code, "giza", StringComparison.Ordinal));
            var empty = loaded.Single(x => string.Equals(x.Code, "empty", StringComparison.Ordinal));

            cairo.Name!.Equals(LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo"))).Should().BeTrue();
            cairo.NameSearch.Should().Be("القاهرة Cairo");
            alex.Notes.Should().BeSameAs(LocalizedText.Empty);
            giza.Notes.Should().BeNull();
            empty.Name.Should().BeNull();
            empty.NameSearch.Should().BeNull();

            // Negative control: ambient UI culture is en-US, but explicit ar-SA still resolves Arabic in memory and SQL
            using (CultureHelper.Use("en-US", "en-US"))
            {
                cairo.Name!.Pick("ar-SA", defaultCulture: "en").Should().Be("القاهرة");

                var pickedArSa = await db
                    .Products.OrderBy(x => x.Code)
                    .Select(LocalizedTextFunctions.PickExpression<LocalizedProduct>(x => x.Name, "ar-SA", "en"))
                    .ToListAsync(AbortToken);
                // Order by Code: alex, cairo, empty, giza
                pickedArSa.Should().Equal("Alexandria", "القاهرة", null, "Giza");

                var pickedArEg = await db
                    .Products.OrderBy(x => x.Code)
                    .Select(LocalizedTextFunctions.PickExpression<LocalizedProduct>(x => x.Name, "ar-EG", "en"))
                    .ToListAsync(AbortToken);
                pickedArEg.Should().Equal("إسكندرية", "القاهرة", null, "Giza");

                // Dynamic parameter culture lookup in SQL
                var dynamicCulture = "ar-EG";
                var dynamicLookup = await db
                    .Products.Where(x => LocalizedTextFunctions.Value(x.Name, dynamicCulture) == "إسكندرية")
                    .Select(x => x.Code)
                    .ToListAsync(AbortToken);
                dynamicLookup.Should().Equal("alex");
            }

            // SQL ordering by resolved English name
            var orderedEn = await db
                .Products.Where(x => x.Name != null)
                .OrderByLocalized(x => x.Name, "en-US")
                .ThenBy(x => x.Code)
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            orderedEn.Should().Equal("alex", "cairo", "giza");

            var orderedEnDesc = await db
                .Products.Where(x => x.Name != null)
                .OrderByLocalizedDescending(x => x.Name, "en-US")
                .ThenBy(x => x.Code)
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            orderedEnDesc.Should().Equal("giza", "cairo", "alex");

            // Exact culture existence filter (must NOT collapse to Name IS NOT NULL)
            var hasArEg = await db
                .Products.WhereHasTranslation(x => x.Name, "ar-eg")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            hasArEg.Should().Equal("alex");

            // WhereLocalizedEquals and WhereLocalizedContains
            var equalsGiza = await db
                .Products.WhereLocalizedEquals(x => x.Name, "fr-FR", "Giza", defaultCulture: "en")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            equalsGiza.Should().Equal("giza");

            var containsAlex = await db
                .Products.WhereLocalizedContains(x => x.Name, "en-GB", "xand")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            containsAlex.Should().Equal("alex");

            // Cross-language search via save-synced column (Arabic + English + shadow column + wildcard escape + empty guard)
            var searchArabic = await db
                .Products.WhereLocalizedSearchContains(x => x.NameSearch, "القاهرة")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            searchArabic.Should().Equal("cairo");

            var searchEnglish = await db
                .Products.WhereLocalizedSearchContains(x => x.NameSearch, "cairo")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            searchEnglish.Should().Equal("cairo");

            var searchShadowWildcard = await db
                .Products.WhereLocalizedSearchContains(x => EF.Property<string?>(x, "NotesSearch"), "100% nile_")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            searchShadowWildcard.Should().Equal("cairo");

            var searchPercentAlone = await db
                .Products.WhereLocalizedSearchContains(x => x.NameSearch, "%")
                .ToListAsync(AbortToken);
            searchPercentAlone.Should().BeEmpty();

            var searchBlank = await db
                .Products.WhereLocalizedSearchContains(x => x.NameSearch, "   ")
                .ToListAsync(AbortToken);
            searchBlank.Should().BeEmpty();

            // Update source LocalizedText and confirm HeadlessDbContext save pipeline updates NameSearch
            cairo.Name = cairo.Name!.With("fr", "Le Caire");
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
            var searchFrench = await db
                .Products.WhereLocalizedSearchContains(x => x.NameSearch, "Le Caire")
                .Select(x => x.Code)
                .ToListAsync(AbortToken);
            searchFrench.Should().Equal("cairo");
        }
    }
}

public abstract class LocalizedTextConformanceDbContext(DbContextOptions options) : HeadlessDbContext(options)
{
    public DbSet<LocalizedProduct> Products => Set<LocalizedProduct>();

    public override string? DefaultSchema => null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<LocalizedProduct>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Code).HasMaxLength(64).IsRequired();
            entity.HasLocalizedSearchColumn(x => x.Name, x => x.NameSearch);
            entity.HasLocalizedSearchColumn(x => x.Notes, "NotesSearch");
        });
    }
}

public sealed class LocalizedProduct : Entity<Guid>
{
    public required string Code { get; init; }

    public LocalizedText? Name { get; set; }

    public string? NameSearch { get; private set; }

    public LocalizedText? Notes { get; set; }
}
