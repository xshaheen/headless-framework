// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Search;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class LocalizedTextSearchModelBuilderTests : TestBase
{
    [Fact]
    public void should_configure_generated_columns_and_gin_trigram_indexes_for_localized_text_properties()
    {
        using var context = new LocalizedSearchModelDbContext(
            new DbContextOptionsBuilder<LocalizedSearchModelDbContext>()
                .UseNpgsql("Host=localhost;Database=app;Username=u;Password=p")
                .Options
        );

        var entity = context.Model.FindEntityType(typeof(CatalogItem))!;
        var arabicKey = entity.FindProperty(nameof(CatalogItem.NameArabicSearch))!;
        var rawKey = entity.FindProperty(nameof(CatalogItem.NameRawSearch))!;
        var customKey = entity.FindProperty("CustomSearch")!;

        arabicKey
            .GetComputedColumnSql()
            .Should()
            .Be("\"headless\".ar_norm_v1(\"headless\".localized_text_v1(\"Name\"))");
        arabicKey.GetIsStored().Should().BeTrue();

        rawKey.GetComputedColumnSql().Should().Be("\"headless\".localized_text_v1(\"Name\")");
        rawKey.GetIsStored().Should().BeTrue();

        customKey
            .GetComputedColumnSql()
            .Should()
            .Be("\"custom\".\"latin_norm_v1\"(\"headless\".localized_text_v1(\"Name\"))");
        customKey.GetIsStored().Should().BeTrue();

        var indexes = entity.GetIndexes().ToList();
        indexes.Should().HaveCount(3);
        indexes.Should().OnlyContain(i => i.GetMethod() == "gin");
    }

    private sealed class LocalizedSearchModelDbContext(DbContextOptions<LocalizedSearchModelDbContext> options)
        : DbContext(options)
    {
        public DbSet<CatalogItem> Items => Set<CatalogItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasHeadlessArabicSearch(ArabicSearchVersion.V1);
            modelBuilder.Entity<CatalogItem>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity
                    .Property(x => x.Name)
                    .HasConversion(v => v!.ToJson(), s => LocalizedText.Parse(s))
                    .HasColumnType("jsonb");
                entity.HasArabicSearchKey(x => x.Name, x => x.NameArabicSearch);
                entity.HasLocalizedTextSearchKey(x => x.Name, x => x.NameRawSearch);
                entity.HasNormalizedSearchKey(x => x.Name, "CustomSearch", "latin_norm_v1", functionSchema: "custom");
            });
        }
    }

    private sealed class CatalogItem
    {
        public int Id { get; init; }

        public LocalizedText? Name { get; set; }

        public string? NameArabicSearch { get; private set; }

        public string? NameRawSearch { get; private set; }
    }
}
