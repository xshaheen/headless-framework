// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Search;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class SearchMatchesAnyTests : TestBase
{
    [Fact]
    public void should_match_either_arabic_key_under_one_empty_key_guard()
    {
        using var context = new ArticlesDbContext();

        var sql = context
            .Articles.WhereArabicSearchMatchesAny([a => a.TitleSearch, b => b.KeywordSearch], "قهوة")
            .ToQueryString();

        sql.Should().Contain("-- @term='قهوة'");
        sql.Should()
            .Contain(
                "WHERE (a.\"TitleSearch\" LIKE '%' || COALESCE(headless.ar_norm_v1(@term), '') || '%' ESCAPE '' "
                    + "OR a.\"KeywordSearch\" LIKE '%' || COALESCE(headless.ar_norm_v1(@term), '') || '%' ESCAPE '') "
                    + "AND length(headless.ar_norm_v1(@term))::int > 0"
            );
    }

    [Fact]
    public void should_match_either_normalized_key_by_word_similarity()
    {
        using var context = new ArticlesDbContext();

        var sql = context
            .Articles.WhereNormalizedSearchMatchesAny(
                [a => a.TitleSearch, a => a.KeywordSearch],
                "coffee",
                t => ArabicSearchFunctions.Key(t),
                SearchMatchMode.WordSimilarity
            )
            .ToQueryString();

        sql.Should().Contain("headless.ar_norm_v1(@term) <% a.\"TitleSearch\"");
        sql.Should().Contain("headless.ar_norm_v1(@term) <% a.\"KeywordSearch\"");
        sql.Should().Contain(") AND length(headless.ar_norm_v1(@term))::int > 0");
    }

    [Fact]
    public void should_match_any_of_more_than_two_keys_shadow_keys_included()
    {
        using var context = new ArticlesDbContext();

        var sql = context
            .Articles.WhereArabicSearchMatchesAny(
                [a => a.TitleSearch, a => a.KeywordSearch, a => EF.Property<string>(a, "ShadowSearch")],
                "قهوة"
            )
            .ToQueryString();

        sql.Should().Contain("a.\"TitleSearch\" LIKE ").And.Contain(" OR a.\"KeywordSearch\" LIKE ");
        sql.Should().Contain(" OR a.\"ShadowSearch\" LIKE ");
    }

    [Fact]
    public void should_match_either_plain_column_with_an_escaped_pattern()
    {
        using var context = new ArticlesDbContext();

        var substring = context
            .Articles.WhereTrigramMatchesAny([a => a.Title, a => a.Keyword], " 50% ")
            .ToQueryString();
        var wordSimilarity = context
            .Articles.WhereTrigramMatchesAny([a => a.Title, a => a.Keyword], "coffe", SearchMatchMode.WordSimilarity)
            .ToQueryString();

        substring.Should().Contain(@"-- @pattern='%50\%%'");
        substring
            .Should()
            .Contain("WHERE a.\"Title\" ILIKE @pattern ESCAPE '\\' OR a.\"Keyword\" ILIKE @pattern ESCAPE '\\'");
        wordSimilarity.Should().Contain("@trimmed <% a.\"Title\"").And.Contain("@trimmed <% a.\"Keyword\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void should_match_no_row_when_the_plain_term_is_blank(string? term)
    {
        using var context = new ArticlesDbContext();

        context
            .Articles.WhereTrigramMatchesAny([a => a.Title, a => a.Keyword], term)
            .ToQueryString()
            .Should()
            .Contain("WHERE FALSE");
    }

    [Fact]
    public void should_reject_invalid_arguments()
    {
        using var context = new ArticlesDbContext();
        var articles = context.Articles;
        Expression<Func<Article, string?>>[] keys = [a => a.TitleSearch];
        const SearchMatchMode unknownMode = (SearchMatchMode)999;

        _Throws<ArgumentNullException>("query", () =>
            ((IQueryable<Article>)null!).WhereArabicSearchMatchesAny(keys, "x")
        );
        _Throws<ArgumentNullException>("searchKeys", () => articles.WhereArabicSearchMatchesAny(null!, "x"));
        _Throws<ArgumentException>("searchKeys", () => articles.WhereArabicSearchMatchesAny([], "x"));
        _Throws<ArgumentException>("searchKeys", () => articles.WhereArabicSearchMatchesAny([keys[0], null!], "x"));
        _Throws<ArgumentOutOfRangeException>("mode", () =>
            articles.WhereArabicSearchMatchesAny(keys, "x", unknownMode)
        );
        _Throws<ArgumentNullException>("normalizer", () =>
            articles.WhereNormalizedSearchMatchesAny(keys, "x", normalizer: null!)
        );
        _Throws<ArgumentNullException>("query", () => ((IQueryable<Article>)null!).WhereTrigramMatchesAny(keys, "x"));
        _Throws<ArgumentNullException>("columns", () => articles.WhereTrigramMatchesAny(null!, "x"));
        _Throws<ArgumentException>("columns", () => articles.WhereTrigramMatchesAny([], "x"));
        _Throws<ArgumentException>("columns", () => articles.WhereTrigramMatchesAny([keys[0], null!], "x"));
        _Throws<ArgumentOutOfRangeException>("mode", () => articles.WhereTrigramMatchesAny(keys, "x", unknownMode));
    }

    private static void _Throws<TException>(string paramName, Func<IQueryable<Article>> act)
        where TException : ArgumentException
    {
        act.Should().Throw<TException>().WithParameterName(paramName);
    }

    private sealed class ArticlesDbContext : DbContext
    {
        public DbSet<Article> Articles => Set<Article>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseNpgsql("Host=localhost;Database=search;Username=postgres;Password=unused");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasHeadlessArabicSearch(ArabicSearchVersion.V1);
            modelBuilder.Entity<Article>(entity =>
            {
                entity.HasArabicSearchKey(a => a.Title, a => a.TitleSearch);
                entity.HasArabicSearchKey(a => a.Keyword, a => a.KeywordSearch);
                entity.HasArabicSearchKey(a => a.Title, "ShadowSearch");
            });
        }
    }

    private sealed class Article
    {
        public int Id { get; set; }

        public string? Title { get; set; }

        public string? Keyword { get; set; }

        public string? TitleSearch { get; set; }

        public string? KeywordSearch { get; set; }
    }
}
