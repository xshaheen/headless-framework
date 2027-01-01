// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Search;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tests;

/// <summary>One term matched against several key columns of a table, each with its own trigram index.</summary>
[Collection<PostgreSqlSearchFixture>]
public sealed class SearchMatchesAnyIntegrationTests(PostgreSqlSearchFixture fixture) : TestBase
{
    [Theory]
    [InlineData(SearchMatchMode.Substring)]
    [InlineData(SearchMatchMode.WordSimilarity)]
    public async Task should_find_rows_by_any_arabic_key_and_nothing_for_a_term_without_a_key(SearchMatchMode mode)
    {
        await using var db = await _CreateDatabaseAsync();

        (await _SearchAsync(db, "قهوه", mode)).Should().Equal(1, 2);
        (await _SearchAsync(db, "تركية", mode)).Should().Equal(1);
        (await _SearchAsync(db, "مشروب", mode)).Should().Equal(2);
        (await _SearchAsync(db, "عصير", mode)).Should().BeEmpty();

        (await _SearchAsync(db, "!!!", mode)).Should().BeEmpty();
        (await _SearchAsync(db, "\u064E\u0651", mode)).Should().BeEmpty("a term of only tashkeel has an empty key");
        (await _SearchAsync(db, null, mode)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("مشرووب")] // a typo of a word in the title of row 2
    [InlineData("القهووة")] // a typo of the keyword of row 2
    public async Task should_find_a_typo_in_any_key_only_by_word_similarity(string typo)
    {
        await using var db = await _CreateDatabaseAsync();

        (await _SearchAsync(db, typo, SearchMatchMode.Substring)).Should().BeEmpty();
        (await _SearchAsync(db, typo, SearchMatchMode.WordSimilarity)).Should().Equal(2);
    }

    [Fact]
    public async Task should_compose_with_other_filters_and_query_filters()
    {
        await using var db = await _CreateDatabaseAsync();

        var visible = db.Articles.WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], "قهوة");

        (await visible.Where(a => a.Id > 1).Select(a => a.Id).ToListAsync(AbortToken)).Should().Equal(2);
        (await visible.IgnoreQueryFilters().OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(AbortToken))
            .Should()
            .Equal(1, 2, 4);
    }

    [Fact]
    public async Task should_find_rows_by_any_plain_column()
    {
        await using var db = await _CreateDatabaseAsync();

        (
            await db
                .Articles.WhereTrigramMatchesAny([a => a.Title, a => a.Keyword], "TEA")
                .Select(a => a.Id)
                .ToListAsync(AbortToken)
        )
            .Should()
            .Equal(3);
        (await db.Articles.WhereTrigramMatchesAny([a => a.Title, a => a.Keyword], " ").ToListAsync(AbortToken))
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData(SearchMatchMode.Substring)]
    [InlineData(SearchMatchMode.WordSimilarity)]
    public async Task should_read_the_trigram_index_of_each_key(SearchMatchMode mode)
    {
        await using var db = await _CreateDatabaseAsync();
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO articles (id, title, keyword) SELECT g, 'عنوان ' || g, 'كلمة ' || g "
                + "FROM generate_series(100, 2100) g; ANALYZE articles;",
            AbortToken
        );

        // One open connection, so the setting covers the EXPLAIN. It explains the command EF Core really sends.
        await db.Database.OpenConnectionAsync(AbortToken);
        await db.Database.ExecuteSqlRawAsync("SET enable_seqscan = off", AbortToken);
        await using var explain = db
            .Articles.WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], "قهوة", mode)
            .CreateDbCommand();
        explain.CommandText = "EXPLAIN " + explain.CommandText;

        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            plan.Add(reader.GetString(0));
        }

        string.Join('\n', plan)
            .Should()
            .Contain("BitmapOr")
            .And.Contain("Bitmap Index Scan on ix_articles_title_search")
            .And.Contain("Bitmap Index Scan on ix_articles_keyword_search");
    }

    private async Task<SearchArticlesDbContext> _CreateDatabaseAsync()
    {
        var connectionString = await fixture.CreateDatabaseAsync(AbortToken);
        using var host = PostgreSqlSearchFixture.CreateHost(connectionString);
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);
        await using var setup = new NpgsqlCommand(
            """
            CREATE EXTENSION pg_trgm;
            CREATE TABLE articles (
                id int PRIMARY KEY,
                title text NULL,
                keyword text NULL,
                is_deleted boolean NOT NULL DEFAULT false,
                title_search text GENERATED ALWAYS AS (headless.ar_norm_v1(title)) STORED,
                keyword_search text GENERATED ALWAYS AS (headless.ar_norm_v1(keyword)) STORED
            );
            CREATE INDEX ix_articles_title_search ON articles USING gin (title_search gin_trgm_ops);
            CREATE INDEX ix_articles_keyword_search ON articles USING gin (keyword_search gin_trgm_ops);
            INSERT INTO articles (id, title, keyword, is_deleted) VALUES
                (1, 'قَهْوَة تركية', NULL, false),
                (2, 'مشروب ساخن', 'القهوة', false),
                (3, 'شاي أخضر', 'green tea', false),
                (4, 'قهوة محذوفة', 'قهوة', true);
            """,
            connection
        );
        await setup.ExecuteNonQueryAsync(AbortToken);

        return new SearchArticlesDbContext(
            new DbContextOptionsBuilder<SearchArticlesDbContext>().UseNpgsql(connectionString).Options
        );
    }

    private static Task<List<int>> _SearchAsync(SearchArticlesDbContext db, string? term, SearchMatchMode mode)
    {
        return db
            .Articles.WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], term, mode)
            .OrderBy(a => a.Id)
            .Select(a => a.Id)
            .ToListAsync(AbortToken);
    }

    private sealed class SearchArticle
    {
        public int Id { get; set; }

        public string? Title { get; set; }

        public string? Keyword { get; set; }

        public bool IsDeleted { get; set; }

        public string? TitleSearch { get; set; }

        public string? KeywordSearch { get; set; }
    }

    private sealed class SearchArticlesDbContext(DbContextOptions<SearchArticlesDbContext> options) : DbContext(options)
    {
        public DbSet<SearchArticle> Articles => Set<SearchArticle>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasHeadlessArabicSearch(ArabicSearchVersion.V1);
            modelBuilder.Entity<SearchArticle>(entity =>
            {
                entity.ToTable("articles");
                entity.Property(a => a.Id).HasColumnName("id");
                entity.Property(a => a.Title).HasColumnName("title");
                entity.Property(a => a.Keyword).HasColumnName("keyword");
                entity.Property(a => a.IsDeleted).HasColumnName("is_deleted");
                entity.Property(a => a.TitleSearch).HasColumnName("title_search");
                entity.Property(a => a.KeywordSearch).HasColumnName("keyword_search");
                entity.HasArabicSearchKey(a => a.Title, a => a.TitleSearch);
                entity.HasArabicSearchKey(a => a.Keyword, a => a.KeywordSearch);
                entity.HasQueryFilter(a => !a.IsDeleted);
            });
        }
    }
}
