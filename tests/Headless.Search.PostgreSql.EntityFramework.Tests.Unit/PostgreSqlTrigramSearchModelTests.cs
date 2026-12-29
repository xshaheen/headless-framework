// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Search;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Tests;

public sealed class PostgreSqlTrigramSearchModelTests : TestBase
{
    [Fact]
    public void should_declare_pg_trgm_and_gin_trigram_index_for_mapped_and_shadow_properties()
    {
        using var context = new TrigramDbContext(static entity =>
        {
            entity.HasTrigramIndex(p => p.Title).HasDatabaseName("ix_articles_title");
            entity.Property<string?>("Summary");
            entity.HasTrigramIndex("Summary").HasDatabaseName("ix_articles_summary");
        });

        var designModel = context.GetService<IDesignTimeModel>().Model;
        var article = designModel.FindEntityType(typeof(Article))!;

        designModel.GetPostgresExtensions().Should().Contain(e => e.Name == "pg_trgm");

        var titleIndex = article
            .GetIndexes()
            .Should()
            .ContainSingle(i => i.GetDatabaseName() == "ix_articles_title")
            .Which;
        titleIndex.Properties.Should().ContainSingle().Which.Name.Should().Be(nameof(Article.Title));
        titleIndex.GetMethod().Should().Be("gin");
        titleIndex.GetOperators().Should().Equal("gin_trgm_ops");

        var summaryIndex = article
            .GetIndexes()
            .Should()
            .ContainSingle(i => i.GetDatabaseName() == "ix_articles_summary")
            .Which;
        summaryIndex.Properties.Should().ContainSingle().Which.Name.Should().Be("Summary");
        summaryIndex.GetMethod().Should().Be("gin");
        summaryIndex.GetOperators().Should().Equal("gin_trgm_ops");
    }

    [Fact]
    public void should_reject_invalid_arguments_for_has_trigram_index()
    {
        using var context = new TrigramDbContext(static entity =>
        {
            var nullProp = () =>
                entity.HasTrigramIndex((System.Linq.Expressions.Expression<Func<Article, string?>>)null!);
            var blankName = () => entity.HasTrigramIndex("  ");

            nullProp.Should().Throw<ArgumentNullException>().WithParameterName("property");
            blankName.Should().Throw<ArgumentException>().WithParameterName("propertyName");
        });

        _ = context.Model;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_keep_unique_or_btree_index_separate_from_trigram_index_in_either_order(bool uniqueFirst)
    {
        using var context = new TrigramDbContext(entity =>
        {
            if (uniqueFirst)
            {
                entity.HasIndex(a => a.Title).IsUnique();
                entity.HasTrigramIndex(a => a.Title);
            }
            else
            {
                entity.HasTrigramIndex(a => a.Title);
                entity.HasIndex(a => a.Title).IsUnique();
            }
        });

        var designModel = context.GetService<IDesignTimeModel>().Model;
        var article = designModel.FindEntityType(typeof(Article))!;
        var indexes = article.GetIndexes().ToList();

        indexes.Should().HaveCount(2);

        var uniqueIndex = indexes.Should().ContainSingle(i => i.IsUnique).Which;
        uniqueIndex.GetMethod().Should().BeNull();

        var trigramIndex = indexes.Should().ContainSingle(i => i.GetMethod() == "gin").Which;
        trigramIndex.IsUnique.Should().BeFalse();
        trigramIndex.GetOperators().Should().Equal("gin_trgm_ops");
    }

    [Fact]
    public void should_hash_and_truncate_overlong_trigram_index_names_within_63_utf8_bytes_without_splitting_surrogates()
    {
        // "IX_" (3) + 43 ASCII bytes + "𝄞" (4 UTF-8 bytes, surrogate pair) puts the surrogate pair straddling
        // the 49-byte prefix limit (63 - 8 hash - 1 underscore - 5 "_trgm" = 49).
        var surrogateTable = new string('a', 43) + "\U0001D11E" + "_extra_table_name";
        var asciiTable = new string('t', 70);

        using var surrogateContext = new TrigramDbContext(entity =>
        {
            entity.ToTable(surrogateTable);
            entity.HasTrigramIndex(a => a.Title);
        });

        using var asciiContext = new TrigramDbContext(entity =>
        {
            entity.ToTable(asciiTable);
            entity.HasTrigramIndex(a => a.Title);
        });

        var surrogateIndex = surrogateContext
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(Article))!
            .GetIndexes()
            .Should()
            .ContainSingle(i => i.GetMethod() == "gin")
            .Which;
        var surrogateName = surrogateIndex.GetDatabaseName()!;

        System.Text.Encoding.UTF8.GetByteCount(surrogateName).Should().BeLessThanOrEqualTo(63);
        surrogateName.Should().EndWith("_trgm");
        surrogateName.Any(char.IsSurrogate).Should().BeFalse("truncation must not leave an unpaired UTF-16 surrogate");

        var asciiIndex = asciiContext
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(Article))!
            .GetIndexes()
            .Should()
            .ContainSingle(i => i.GetMethod() == "gin")
            .Which;
        var asciiName = asciiIndex.GetDatabaseName()!;

        System.Text.Encoding.UTF8.GetByteCount(asciiName).Should().BeLessThanOrEqualTo(63);
        asciiName.Should().EndWith("_trgm");
        asciiName.Should().NotBe(surrogateName);
    }

    [Fact]
    public void should_translate_substring_trigram_match_with_ilike_and_escaped_wildcards()
    {
        using var context = new TrigramDbContext();

        var sql = context.Articles.WhereTrigramMatches(a => a.Title, "  50%_\\off  ").ToQueryString();

        sql.Should().Contain(@"-- @pattern='%50\%\_\\off%'");
        sql.Should().Contain("\"Title\" ILIKE @pattern ESCAPE '\\'");
        sql.Should().NotContain("<%");
    }

    [Fact]
    public void should_translate_word_similarity_trigram_match_with_ilike_or_operator()
    {
        using var context = new TrigramDbContext();

        var sql = context
            .Articles.WhereTrigramMatches(a => a.Title, "  postgrsql  ", SearchMatchMode.WordSimilarity)
            .ToQueryString();

        sql.Should().Contain("-- @pattern='%postgrsql%'");
        sql.Should().Contain("-- @trimmed='postgrsql'");
        sql.Should().Contain("\"Title\" ILIKE @pattern ESCAPE '\\'");
        sql.Should().Contain("@trimmed <% ");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_emit_false_predicate_when_trigram_search_term_is_blank(string? term)
    {
        using var context = new TrigramDbContext();

        var sql = context
            .Articles.WhereTrigramMatches(a => a.Title, term, SearchMatchMode.WordSimilarity)
            .ToQueryString();

        sql.Should().Contain("WHERE FALSE");
    }

    [Fact]
    public void should_translate_order_by_and_then_by_trigram_rank_with_coalesced_zero()
    {
        using var context = new TrigramDbContext();

        var primarySql = context
            .Articles.OrderByTrigramRank(a => a.Title, "  postgres  ")
            .ThenBy(a => a.Id)
            .ToQueryString();
        var secondarySql = context.Articles.OrderBy(a => a.Id).ThenByTrigramRank(a => a.Title, null).ToQueryString();

        primarySql.Should().Contain("-- @trimmed='postgres'");
        primarySql.Should().Contain("COALESCE(word_similarity(@trimmed, ");
        primarySql.Should().Contain("0.0) DESC, ");

        secondarySql.Should().Contain("-- @trimmed=''");
        secondarySql.Should().Contain("ORDER BY a.\"Id\", COALESCE(word_similarity(@trimmed, ");
        secondarySql.Should().Contain("0.0) DESC");
    }

    [Fact]
    public void should_reject_invalid_arguments_for_trigram_queryable_helpers()
    {
        using var context = new TrigramDbContext();

        var whereNullQuery = () =>
            HeadlessPostgreSqlSearchQueryableExtensions.WhereTrigramMatches<Article>(null!, a => a.Title, "foo");
        var whereNullColumn = () => context.Articles.WhereTrigramMatches(null!, "foo");
        var whereInvalidMode = () => context.Articles.WhereTrigramMatches(a => a.Title, "foo", (SearchMatchMode)999);
        var orderNullQuery = () =>
            HeadlessPostgreSqlSearchQueryableExtensions.OrderByTrigramRank<Article>(null!, a => a.Title, "foo");
        var orderNullColumn = () => context.Articles.OrderByTrigramRank(null!, "foo");
        var thenNullQuery = () =>
            HeadlessPostgreSqlSearchQueryableExtensions.ThenByTrigramRank<Article>(null!, a => a.Title, "foo");
        var thenNullColumn = () => context.Articles.OrderBy(a => a.Id).ThenByTrigramRank(null!, "foo");

        whereNullQuery.Should().Throw<ArgumentNullException>().WithParameterName("query");
        whereNullColumn.Should().Throw<ArgumentNullException>().WithParameterName("column");
        whereInvalidMode.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("mode");
        orderNullQuery.Should().Throw<ArgumentNullException>().WithParameterName("query");
        orderNullColumn.Should().Throw<ArgumentNullException>().WithParameterName("column");
        thenNullQuery.Should().Throw<ArgumentNullException>().WithParameterName("query");
        thenNullColumn.Should().Throw<ArgumentNullException>().WithParameterName("column");
    }

    [Fact]
    public void should_configure_normalized_search_key_for_mapped_and_shadow_properties()
    {
        using var context = new NormalizedDbContext(
            static (_, entity) =>
            {
                entity.Property(a => a.Title).HasColumnName("title_text");
                entity.HasNormalizedSearchKey(
                    a => a.Title,
                    a => a.TitleSearch,
                    "latin_norm_v1",
                    functionSchema: "headless"
                );
                entity.HasNormalizedSearchKey(a => a.Title, "shadow_key", "custom_norm", sourceColumn: "raw_title");
            }
        );

        var designModel = context.GetService<IDesignTimeModel>().Model;
        var article = designModel.FindEntityType(typeof(NormalizedArticle))!;
        var mappedKey = article.FindProperty(nameof(NormalizedArticle.TitleSearch))!;
        var shadowKey = article.FindProperty("shadow_key")!;

        mappedKey.GetComputedColumnSql().Should().Be("\"headless\".\"latin_norm_v1\"(\"title_text\")");
        mappedKey.GetIsStored().Should().BeTrue();
        shadowKey.IsShadowProperty().Should().BeTrue();
        shadowKey.GetComputedColumnSql().Should().Be("\"custom_norm\"(\"raw_title\")");
        shadowKey.GetIsStored().Should().BeTrue();
        article.GetIndexes().Should().HaveCount(2);
        designModel.GetPostgresExtensions().Should().Contain(e => e.Name == "pg_trgm");
    }

    [Fact]
    public void should_translate_normalized_search_matches_and_rank_with_custom_db_function()
    {
        using var context = new NormalizedDbContext();

        var substringSql = context
            .Articles.WhereNormalizedSearchMatches(a => a.TitleSearch, "Café", t => CustomSearchFunctions.LatinNorm(t))
            .ToQueryString();
        var wordSql = context
            .Articles.WhereNormalizedSearchMatches(
                a => a.TitleSearch,
                "Cafe",
                t => CustomSearchFunctions.LatinNorm(t),
                SearchMatchMode.WordSimilarity
            )
            .OrderByNormalizedSearchRank(a => a.TitleSearch, "Cafe", t => CustomSearchFunctions.LatinNorm(t))
            .ThenBy(a => a.Id)
            .ToQueryString();
        var thenBySql = context
            .Articles.OrderBy(a => a.Id)
            .ThenByNormalizedSearchRank(a => a.TitleSearch, "Cafe", t => CustomSearchFunctions.LatinNorm(t))
            .ToQueryString();

        substringSql.Should().Contain("-- @term='Café'");
        substringSql.Should().Contain("\"TitleSearch\" LIKE '%' || COALESCE(headless.latin_norm_v1(@term), '') || '%'");
        substringSql.Should().Contain("length(headless.latin_norm_v1(@term))::int > 0");
        substringSql.Should().NotContain("<%");

        wordSql.Should().Contain("headless.latin_norm_v1(@term) <% ");
        wordSql.Should().Contain("COALESCE(word_similarity(headless.latin_norm_v1(@term");
        wordSql.Should().Contain("0.0) DESC, ");

        thenBySql.Should().Contain("ORDER BY a.\"Id\", COALESCE(word_similarity(headless.latin_norm_v1(@term), ");
    }

    [Fact]
    public void should_reject_invalid_arguments_for_normalized_search_helpers()
    {
        using var context = new NormalizedDbContext();

        var nullNormalizerWhere = () => context.Articles.WhereNormalizedSearchMatches(a => a.TitleSearch, "foo", null!);
        var invalidModeWhere = () =>
            context.Articles.WhereNormalizedSearchMatches(
                a => a.TitleSearch,
                "foo",
                t => CustomSearchFunctions.LatinNorm(t),
                (SearchMatchMode)999
            );
        var nullNormalizerOrder = () => context.Articles.OrderByNormalizedSearchRank(a => a.TitleSearch, "foo", null!);
        var nullNormalizerThen = () =>
            context.Articles.OrderBy(a => a.Id).ThenByNormalizedSearchRank(a => a.TitleSearch, "foo", null!);

        nullNormalizerWhere.Should().Throw<ArgumentNullException>().WithParameterName("normalizer");
        invalidModeWhere.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("mode");
        nullNormalizerOrder.Should().Throw<ArgumentNullException>().WithParameterName("normalizer");
        nullNormalizerThen.Should().Throw<ArgumentNullException>().WithParameterName("normalizer");
    }

    [Fact]
    public void should_rebuild_normalized_search_key_with_set_expression()
    {
        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");

        migration.SetNormalizedSearchKeyExpression(
            "articles",
            "title_search",
            "title",
            "latin_norm_v2",
            schema: "app",
            functionSchema: "headless"
        );
        migration.SetNormalizedSearchKeyExpression("articles", "title_search", "title", "latin_norm_v2");

        migration.Operations.Should().HaveCount(2);
        migration
            .Operations[0]
            .Should()
            .BeOfType<SqlOperation>()
            .Which.Sql.Should()
            .Be(
                "ALTER TABLE \"app\".\"articles\" ALTER COLUMN \"title_search\" SET EXPRESSION AS "
                    + "(\"headless\".\"latin_norm_v2\"(\"title\"));"
            );
        migration
            .Operations[1]
            .Should()
            .BeOfType<SqlOperation>()
            .Which.Sql.Should()
            .Be(
                "ALTER TABLE \"articles\" ALTER COLUMN \"title_search\" SET EXPRESSION AS "
                    + "(\"latin_norm_v2\"(\"title\"));"
            );
    }

    private sealed class TrigramDbContext(
        Action<Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Article>>? configure = null
    ) : DbContext
    {
        public DbSet<Article> Articles => Set<Article>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder
                .UseNpgsql("Host=localhost;Database=search;Username=postgres;Password=unused")
                .ReplaceService<IModelCacheKeyFactory, PerInstanceModelCacheKeyFactory>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            configure?.Invoke(modelBuilder.Entity<Article>());
        }
    }

    private sealed class NormalizedDbContext(
        Action<
            ModelBuilder,
            Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<NormalizedArticle>
        >? configure = null
    ) : DbContext
    {
        public DbSet<NormalizedArticle> Articles => Set<NormalizedArticle>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder
                .UseNpgsql("Host=localhost;Database=search;Username=postgres;Password=unused")
                .ReplaceService<IModelCacheKeyFactory, PerInstanceModelCacheKeyFactory>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder
                .HasDbFunction(() => CustomSearchFunctions.LatinNorm(default))
                .HasSchema("headless")
                .HasName("latin_norm_v1")
                .IsNullable();

            configure?.Invoke(modelBuilder, modelBuilder.Entity<NormalizedArticle>());
        }
    }

    private static class CustomSearchFunctions
    {
        public static string? LatinNorm(string? value) => throw new NotSupportedException();
    }

    private sealed class PerInstanceModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context, designTime);
    }

    private sealed class Article
    {
        public int Id { get; set; }

        public string? Title { get; set; }
    }

    private sealed class NormalizedArticle
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? TitleSearch { get; set; }
    }
}
