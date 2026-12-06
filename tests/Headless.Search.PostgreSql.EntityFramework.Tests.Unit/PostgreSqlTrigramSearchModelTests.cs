// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Search;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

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

    private sealed class PerInstanceModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context, designTime);
    }

    private sealed class Article
    {
        public int Id { get; set; }

        public string? Title { get; set; }
    }
}
