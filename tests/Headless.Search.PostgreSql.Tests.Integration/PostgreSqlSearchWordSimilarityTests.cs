// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Tests;

/// <summary>
/// General PostgreSQL <c>pg_trgm</c> word-similarity matching, ranking, session threshold injection, and database
/// readiness checks — both language-agnostic and composed with Arabic search keys — against real PostgreSQL.
/// </summary>
[Collection<PostgreSqlSearchFixture>]
public sealed class PostgreSqlSearchWordSimilarityTests(PostgreSqlSearchFixture fixture) : TestBase
{
    [Fact]
    public async Task should_set_session_word_similarity_threshold_across_discard_all_and_respect_operator_override()
    {
        var dbConnectionString = await fixture.CreateDatabaseAsync(AbortToken);
        await using (var setup = new NpgsqlConnection(dbConnectionString))
        {
            await setup.OpenAsync(AbortToken);
            await _ExecuteAsync(setup, "CREATE EXTENSION pg_trgm");
        }

        var withFloor = PostgreSqlSearch.WithWordSimilarityThreshold(dbConnectionString);
        await using (var connection = new NpgsqlConnection(withFloor))
        {
            await connection.OpenAsync(AbortToken);
            (await _ShowThresholdAsync(connection)).Should().Be("0.5");

            // DISCARD ALL resets session settings back to their connection-startup defaults.
            await _ExecuteAsync(connection, "SET pg_trgm.word_similarity_threshold = 0.8");
            await _ExecuteAsync(connection, "DISCARD ALL");
            (await _ShowThresholdAsync(connection)).Should().Be("0.5");
        }

        var operatorOverride = new NpgsqlConnectionStringBuilder(dbConnectionString)
        {
            Options = "-c pg_trgm.word_similarity_threshold=0.7",
        }.ConnectionString;
        var preserved = PostgreSqlSearch.WithWordSimilarityThreshold(operatorOverride);
        await using var overrideConnection = new NpgsqlConnection(preserved);
        await overrideConnection.OpenAsync(AbortToken);
        (await _ShowThresholdAsync(overrideConnection)).Should().Be("0.7");
    }

    [Fact]
    public async Task should_match_escape_and_rank_generic_text_columns_without_arabic_search_setup()
    {
        var dbConnectionString = PostgreSqlSearch.WithWordSimilarityThreshold(
            await fixture.CreateDatabaseAsync(AbortToken)
        );
        await using (var setup = new NpgsqlConnection(dbConnectionString))
        {
            await setup.OpenAsync(AbortToken);
            await _ExecuteAsync(
                setup,
                """
                CREATE EXTENSION pg_trgm;
                CREATE TABLE articles (
                    id int PRIMARY KEY,
                    title text NULL
                );
                CREATE INDEX ix_articles_title ON articles USING gin (title gin_trgm_ops);
                INSERT INTO articles (id, title) VALUES
                    (1, NULL),
                    (2, 'PostgreSQL Performance Guide'),
                    (3, 'Postgres Tuning'),
                    (4, '50% Discount on Books'),
                    (5, '500 Books Catalog');
                """
            );
        }

        await using var db = new ArticlesDbContext(
            new DbContextOptionsBuilder<ArticlesDbContext>().UseNpgsql(dbConnectionString).Options
        );

        // Case-insensitive substring match + literal '%' escaping (does not match "500 Books Catalog").
        (await db.Articles.WhereTrigramMatches(a => a.Title, "50%").Select(a => a.Id).ToListAsync(AbortToken))
            .Should()
            .Equal(4);

        // Blank / null terms return no rows.
        (
            await db
                .Articles.WhereTrigramMatches(a => a.Title, "   ", SearchMatchMode.WordSimilarity)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty();
        (
            await db
                .Articles.WhereTrigramMatches(a => a.Title, null, SearchMatchMode.WordSimilarity)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty();

        // WordSimilarity finds a single-character typo ("postgrsql" -> "PostgreSQL Performance Guide").
        (await db.Articles.WhereTrigramMatches(a => a.Title, "postgrsql").Select(a => a.Id).ToListAsync(AbortToken))
            .Should()
            .BeEmpty("Substring mode rejects typos");

        (
            await db
                .Articles.WhereTrigramMatches(a => a.Title, "postgrsql", SearchMatchMode.WordSimilarity)
                .OrderByTrigramRank(a => a.Title, "postgrsql")
                .ThenBy(a => a.Id)
                .Select(a => a.Id)
                .ToListAsync(AbortToken)
        )
            .Should()
            .Equal(2, 3);

        // Ranking puts exact word match ahead of partial word match and keeps NULL rows last.
        var rankedIds = await db
            .Articles.OrderByTrigramRank(a => a.Title, "PostgreSQL")
            .ThenBy(a => a.Id)
            .Select(a => a.Id)
            .ToListAsync(AbortToken);

        rankedIds.Should().HaveElementAt(0, 2);
        rankedIds.Should().HaveElementAt(1, 3);
        rankedIds[^1].Should().Be(5);
        rankedIds.IndexOf(1).Should().BeGreaterThan(1, "NULL title must not sort ahead of matching rows");

        // Secondary ranking via ThenByTrigramRank.
        var secondaryRanked = await db
            .Articles.Where(a => a.Id == 2 || a.Id == 3)
            .OrderBy(a => a.Title != null)
            .ThenByTrigramRank(a => a.Title, "PostgreSQL")
            .Select(a => a.Id)
            .ToListAsync(AbortToken);

        secondaryRanked.Should().Equal(2, 3);
    }

    [Fact]
    public async Task should_match_single_letter_typos_and_substrings_in_arabic_word_similarity_mode()
    {
        var rawConnectionString = await fixture.CreateDatabaseAsync(AbortToken);
        var flooredConnectionString = PostgreSqlSearch.WithWordSimilarityThreshold(rawConnectionString);

        using var host = PostgreSqlSearchFixture.CreateHost(flooredConnectionString, services =>
            _AddPeopleContext(services, flooredConnectionString)
        );
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PeopleDbContext>();
        db.People.AddRange(
            new Person { Name = "إبراهيم محمد" },
            new Person { Name = "أحمد علي" },
            new Person { Name = "فاطمة الزهراء" }
        );
        await db.SaveChangesAsync(AbortToken);

        // "ابرهيم" vs "ابراهيم" has word_similarity = 0.5: Substring misses it, WordSimilarity at 0.5 finds it.
        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, "ابرهيم")
                .Select(p => p.Name)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty("exact normalized substring misses a typo");

        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, "ابرهيم", SearchMatchMode.WordSimilarity)
                .Select(p => p.Name)
                .ToListAsync(AbortToken)
        )
            .Should()
            .Equal("إبراهيم محمد");

        // Substring matches inside a word ("حمد" inside "محمد" and "احمد") stay matched via the LIKE arm.
        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, "حمد", SearchMatchMode.WordSimilarity)
                .OrderBy(p => p.Id)
                .Select(p => p.Name)
                .ToListAsync(AbortToken)
        )
            .Should()
            .Equal("إبراهيم محمد", "أحمد علي");

        // Empty-key terms stay excluded in WordSimilarity mode too.
        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, "!!!", SearchMatchMode.WordSimilarity)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty();
        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, "\u064E\u0651", SearchMatchMode.WordSimilarity)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty();
        (
            await db
                .People.WhereArabicSearchMatches(p => p.NameSearch, null, SearchMatchMode.WordSimilarity)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty();

        // Without the 0.5 floor, PostgreSQL's default 0.6 misses the 0.5-scoring typo.
        await using var defaultThresholdDb = new PeopleDbContext(
            new DbContextOptionsBuilder<PeopleDbContext>().UseNpgsql(rawConnectionString).Options
        );
        (
            await defaultThresholdDb
                .People.WhereArabicSearchMatches(p => p.NameSearch, "ابرهيم", SearchMatchMode.WordSimilarity)
                .Select(p => p.Name)
                .ToListAsync(AbortToken)
        )
            .Should()
            .BeEmpty("PostgreSQL's default 0.6 threshold rejects a 0.5 word_similarity match");
    }

    [Fact]
    public async Task should_rank_exact_matches_ahead_of_typos_and_sort_null_keys_last()
    {
        var connectionString = PostgreSqlSearch.WithWordSimilarityThreshold(
            await fixture.CreateDatabaseAsync(AbortToken)
        );
        using var host = PostgreSqlSearchFixture.CreateHost(connectionString, services =>
            _AddPeopleContext(services, connectionString)
        );
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync(AbortToken);
            // Allow a NULL source so its generated search key is NULL, proving DESC NULLS FIRST does not win.
            await _ExecuteAsync(conn, "ALTER TABLE people ALTER COLUMN name DROP NOT NULL");
            await _ExecuteAsync(
                conn,
                """
                INSERT INTO people (id, name) VALUES
                    (1, NULL),
                    (2, 'إبراهيمي علي'),
                    (3, 'إبراهيم علي'),
                    (4, 'فاطمة الزهراء');
                """
            );
        }

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PeopleDbContext>();

        var rankedIds = await db
            .People.OrderByArabicSearchRank(p => p.NameSearch, "إبراهيم")
            .ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(AbortToken);

        // Exact word match (3) > partial word match (2) > faint trigram overlap (4, shares leading alef) > NULL key (1, 0.0).
        // Without COALESCE(..., 0.0), PostgreSQL's DESC NULLS FIRST would place row 1 ahead of row 3.
        rankedIds.Should().Equal(3, 2, 4, 1);

        // Secondary ranking via ThenByArabicSearchRank breaks ties within a primary ordering group.
        var secondaryRankedIds = await db
            .People.Where(p => p.Id == 2 || p.Id == 3)
            .OrderBy(p => p.NameSearch != null)
            .ThenByArabicSearchRank(p => p.NameSearch, "إبراهيم")
            .Select(p => p.Id)
            .ToListAsync(AbortToken);

        secondaryRankedIds.Should().Equal(3, 2);
    }

    [Fact]
    public async Task should_serve_word_similarity_query_from_the_trigram_index()
    {
        var connectionString = PostgreSqlSearch.WithWordSimilarityThreshold(
            await fixture.CreateDatabaseAsync(AbortToken)
        );
        using var host = PostgreSqlSearchFixture.CreateHost(connectionString, services =>
            _AddPeopleContext(services, connectionString)
        );
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            "INSERT INTO people (name) SELECT 'اسم ' || g FROM generate_series(1, 2000) g; ANALYZE people;"
        );
        await _ExecuteAsync(connection, "SET enable_seqscan = off");

        await using var explain = new NpgsqlCommand(
            "EXPLAIN SELECT id FROM people WHERE ("
                + "name_search LIKE '%' || COALESCE(headless.ar_norm_v1($1), '') || '%' ESCAPE '' "
                + "OR headless.ar_norm_v1($1) <% name_search"
                + ") AND length(headless.ar_norm_v1($1))::int > 0",
            connection
        );
        explain.Parameters.Add(new NpgsqlParameter { Value = "ابرهيم" });
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            plan.Add(reader.GetString(0));
        }

        string.Join('\n', plan).Should().Contain("Bitmap Index Scan on ix_people_name_search");
    }

    [Fact]
    public async Task should_verify_readiness_and_diagnose_missing_function_missing_pg_trgm_and_c_locale()
    {
        // 1. Default check (trigrams only) fails naming pg_trgm; RequireArabicSearch fails naming missing schema/function.
        var emptyDb = await fixture.CreateDatabaseAsync(AbortToken);
        var defaultMissingTrgm = () => PostgreSqlSearch.EnsureReadyAsync(emptyDb, AbortToken);
        await defaultMissingTrgm
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*pg_trgm*not installed*");

        var missingSchema = () => PostgreSqlSearch.EnsureReadyAsync(emptyDb, o => o.RequireArabicSearch(), AbortToken);
        await missingSchema
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*ar_norm_v1*missing*schema does not exist*");

        // 2. Schema exists, function missing (42883)
        await using (var conn = new NpgsqlConnection(emptyDb))
        {
            await conn.OpenAsync(AbortToken);
            await _ExecuteAsync(conn, "CREATE SCHEMA headless");
        }

        var missingFunction = () =>
            PostgreSqlSearch.EnsureReadyAsync(emptyDb, o => o.RequireArabicSearch(), AbortToken);
        await missingFunction.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ar_norm_v1*missing*");

        // 3. Function provisioned, pg_trgm missing (42883)
        using (var host = PostgreSqlSearchFixture.CreateHost(emptyDb))
        {
            await host.Services.ProvisionResourcesAsync(AbortToken);
        }

        var missingTrgm = () => PostgreSqlSearch.EnsureReadyAsync(emptyDb, o => o.RequireArabicSearch(), AbortToken);
        await missingTrgm.Should().ThrowAsync<InvalidOperationException>().WithMessage("*pg_trgm*not installed*");

        // Without RequireTrigrams, the provisioned function alone is ready.
        await PostgreSqlSearch.EnsureReadyAsync(
            emptyDb,
            o =>
            {
                o.RequireTrigrams = false;
                o.RequireArabicSearch();
            },
            AbortToken
        );

        // 4. pg_trgm + custom function + Arabic function on UTF-8 database -> all readiness checks + health checks report Healthy.
        await using (var conn = new NpgsqlConnection(emptyDb))
        {
            await conn.OpenAsync(AbortToken);
            await _ExecuteAsync(
                conn,
                """
                CREATE EXTENSION pg_trgm;
                CREATE SCHEMA custom;
                CREATE FUNCTION custom.lower_trim(value text) RETURNS text
                    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                    RETURN btrim(lower(value));
                """
            );
        }

        await PostgreSqlSearch.EnsureReadyAsync(emptyDb, AbortToken);
        await PostgreSqlSearch.EnsureReadyAsync(
            emptyDb,
            o => o.RequireArabicSearch().RequireFunction("lower_trim", "  Café  ", "café", schema: "custom"),
            AbortToken
        );

        var wrongCustomOutput = () =>
            PostgreSqlSearch.EnsureReadyAsync(
                emptyDb,
                o => o.RequireFunction("lower_trim", "  Café  ", "wrong", schema: "custom"),
                AbortToken
            );
        await wrongCustomOutput
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*lower_trim*expected 'wrong'*");

        var healthyDefault = await _RunHealthCheckAsync(emptyDb);
        healthyDefault.Status.Should().Be(HealthStatus.Healthy);

        var healthyWithFunctions = await _RunHealthCheckAsync(emptyDb, o =>
            o.RequireArabicSearch().RequireFunction("lower_trim", "  Café  ", "café", schema: "custom")
        );
        healthyWithFunctions.Status.Should().Be(HealthStatus.Healthy);

        // 5. pg_trgm + function on LC_CTYPE = 'C' database -> fails naming LC_CTYPE, health check Unhealthy.
        var cLocaleDb = await fixture.CreateDatabaseAsync(AbortToken, lcCtype: "C");
        using (var host = PostgreSqlSearchFixture.CreateHost(cLocaleDb))
        {
            await host.Services.ProvisionResourcesAsync(AbortToken);
        }

        await using (var conn = new NpgsqlConnection(cLocaleDb))
        {
            await conn.OpenAsync(AbortToken);
            await _ExecuteAsync(conn, "CREATE EXTENSION pg_trgm");
        }

        var cLocaleDefault = () => PostgreSqlSearch.EnsureReadyAsync(cLocaleDb, AbortToken);
        await cLocaleDefault.Should().ThrowAsync<InvalidOperationException>().WithMessage("*zero trigrams*LC_CTYPE*");

        var cLocaleWithArabic = () =>
            PostgreSqlSearch.EnsureReadyAsync(cLocaleDb, o => o.RequireArabicSearch(), AbortToken);
        await cLocaleWithArabic
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*zero trigrams*LC_CTYPE*");

        await PostgreSqlSearch.EnsureReadyAsync(
            cLocaleDb,
            o =>
            {
                o.RequireTrigrams = false;
                o.RequireArabicSearch();
            },
            AbortToken
        );

        var unhealthyReport = await _RunHealthCheckAsync(cLocaleDb, o => o.RequireArabicSearch());
        unhealthyReport.Status.Should().Be(HealthStatus.Unhealthy);
        unhealthyReport
            .Entries[PostgreSqlSearchHealthChecksExtensions.DefaultName]
            .Description.Should()
            .Contain("LC_CTYPE");
    }

    [Fact]
    public async Task should_diagnose_missing_objects_without_aborting_an_active_transaction()
    {
        var emptyDb = await fixture.CreateDatabaseAsync(AbortToken);
        await using var connection = new NpgsqlConnection(emptyDb);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        var act = async () =>
            await PostgreSqlSearch.EnsureReadyAsync(connection, o => o.RequireArabicSearch(), AbortToken);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*ar_norm_v1*missing*schema does not exist*");

        // The caller's transaction must remain active and usable after the readiness failure.
        await using var probe = new NpgsqlCommand("SELECT 1", connection, transaction);
        (await probe.ExecuteScalarAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_create_search_functions_even_when_an_overload_with_different_argument_types_exists()
    {
        var dbConnectionString = await fixture.CreateDatabaseAsync(AbortToken);
        await using (var conn = new NpgsqlConnection(dbConnectionString))
        {
            await conn.OpenAsync(AbortToken);
            await _ExecuteAsync(
                conn,
                """
                CREATE SCHEMA headless;
                CREATE FUNCTION headless.ar_norm_v1(a text, b text) RETURNS text
                    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                    RETURN a || b;
                CREATE FUNCTION headless.localized_text_v1(a text) RETURNS text
                    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                    RETURN a;
                """
            );
        }

        var hostBuilder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        hostBuilder.Services.AddHeadlessSearch(setup =>
            setup.UsePostgreSql(dbConnectionString).AddArabicSearch().AddLocalizedTextSearch()
        );
        using var host = hostBuilder.Build();

        await host.Services.ProvisionResourcesAsync(AbortToken);

        await PostgreSqlSearch.EnsureReadyAsync(
            dbConnectionString,
            o =>
            {
                o.RequireTrigrams = false;
                o.RequireArabicSearch();
                o.RequireLocalizedTextSearch();
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_provision_and_report_healthy_when_inheriting_password_stripped_shared_datasource()
    {
        var dbConnectionString = await fixture.CreateDatabaseAsync(AbortToken);
        await using (var setup = new NpgsqlConnection(dbConnectionString))
        {
            await setup.OpenAsync(AbortToken);
            await _ExecuteAsync(setup, "CREATE EXTENSION pg_trgm");
        }

        var csb = new NpgsqlConnectionStringBuilder(dbConnectionString) { PersistSecurityInfo = false };
        await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

        var hostBuilder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        hostBuilder.Services.AddPostgreSqlSql(dataSource);
        hostBuilder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql().AddArabicSearch());
        hostBuilder.Services.AddHealthChecks().AddPostgreSqlSearch(configure: o => o.RequireArabicSearch());
        using var host = hostBuilder.Build();

        await host.Services.ProvisionResourcesAsync(AbortToken);

        var report = await host
            .Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(
                static registration =>
                    string.Equals(
                        registration.Name,
                        PostgreSqlSearchHealthChecksExtensions.DefaultName,
                        StringComparison.Ordinal
                    ),
                AbortToken
            );

        report.Status.Should().Be(HealthStatus.Healthy);
    }

    private static async Task<HealthReport> _RunHealthCheckAsync(
        string connectionString,
        Action<PostgreSqlSearchReadinessOptions>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString));
        services.AddHealthChecks().AddPostgreSqlSearch(configure: configure);

        await using var provider = services.BuildServiceProvider();

        return await provider
            .GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(
                static registration =>
                    string.Equals(
                        registration.Name,
                        PostgreSqlSearchHealthChecksExtensions.DefaultName,
                        StringComparison.Ordinal
                    ),
                AbortToken
            );
    }

    private static async Task<string> _ShowThresholdAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SHOW pg_trgm.word_similarity_threshold", connection);

        return (string)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private static void _AddPeopleContext(IServiceCollection services, string connectionString)
    {
        services.AddDbContext<PeopleDbContext>(options => options.UseNpgsql(connectionString));
        services.AddDbContextMigrations<PeopleDbContext>();
    }

    private static async Task _ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    [Fact]
    public async Task should_provision_verify_and_query_custom_latin_search_rule_set_without_arabic_search()
    {
        var latinRulesBuilder = new SearchRuleSetBuilder().Output('0', '9').Output('a', 'z');

        for (var c = 'A'; c <= 'Z'; c++)
        {
            latinRulesBuilder.Map(c, (char)(c + 0x20));
        }

        var latinRules = latinRulesBuilder
            .MapRange('e', 0x00C8, 0x00CB)
            .MapRange('e', 0x00E8, 0x00EB)
            .Expand("ss", 0x00DF)
            .Expand("oe", 0x0152, 0x0153)
            .Delete(0x0300, 0x036F)
            .Build();

        var dbConnectionString = PostgreSqlSearch.WithWordSimilarityThreshold(
            await fixture.CreateDatabaseAsync(AbortToken)
        );

        var hostBuilder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        hostBuilder.Services.AddHeadlessSearch(setup =>
            setup.UsePostgreSql(dbConnectionString).AddSearchFunction("LatinSearch", "1", "latin_norm_v1", latinRules)
        );
        using var host = hostBuilder.Build();
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using (var setup = new NpgsqlConnection(dbConnectionString))
        {
            await setup.OpenAsync(AbortToken);
            await _ExecuteAsync(
                setup,
                """
                CREATE EXTENSION pg_trgm;
                CREATE TABLE catalog_items (
                    id int PRIMARY KEY,
                    title text NOT NULL,
                    title_search text GENERATED ALWAYS AS ("headless"."latin_norm_v1"(title)) STORED
                );
                CREATE INDEX ix_catalog_items_title_search ON catalog_items USING gin (title_search gin_trgm_ops);
                INSERT INTO catalog_items (id, title) VALUES
                    (1, 'Café Crème'),
                    (2, 'Berliner Straße'),
                    (3, 'Cœur de Lion'),
                    (4, 'Espresso Roast');
                """
            );
        }

        // Readiness check verifies pg_trgm + custom latin_norm_v1 with no Arabic dependency.
        await PostgreSqlSearch.EnsureReadyAsync(
            dbConnectionString,
            o => o.RequireFunction("latin_norm_v1", "Café Crème", latinRules.Normalize("Café Crème")),
            AbortToken
        );

        var options = new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(dbConnectionString).Options;
        await using var db = new CatalogDbContext(options);

        // Accent-insensitive exact substring match
        var cafeIds = await db
            .Items.WhereNormalizedSearchMatches(i => i.TitleSearch, "cafe", t => CustomLatinFunctions.LatinNorm(t))
            .Select(i => i.Id)
            .ToListAsync(AbortToken);
        cafeIds.Should().Equal(1);

        // Expansion + typo-tolerant word similarity match ("strasse" with typo "strase")
        var strasseIds = await db
            .Items.WhereNormalizedSearchMatches(
                i => i.TitleSearch,
                "strase",
                t => CustomLatinFunctions.LatinNorm(t),
                SearchMatchMode.WordSimilarity
            )
            .OrderByNormalizedSearchRank(i => i.TitleSearch, "strase", t => CustomLatinFunctions.LatinNorm(t))
            .Select(i => i.Id)
            .ToListAsync(AbortToken);
        strasseIds.Should().Equal(2);

        // Ligature expansion ("Cœur" -> "coeur")
        var coeurIds = await db
            .Items.WhereNormalizedSearchMatches(i => i.TitleSearch, "coeur", t => CustomLatinFunctions.LatinNorm(t))
            .Select(i => i.Id)
            .ToListAsync(AbortToken);
        coeurIds.Should().Equal(3);
    }

    private static class CustomLatinFunctions
    {
        public static string? LatinNorm(string? value) => throw new NotSupportedException();
    }

    private sealed class CatalogItem
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? TitleSearch { get; set; }
    }

    private sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options) : DbContext(options)
    {
        public DbSet<CatalogItem> Items => Set<CatalogItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder
                .HasDbFunction(() => CustomLatinFunctions.LatinNorm(default))
                .HasSchema("headless")
                .HasName("latin_norm_v1")
                .IsNullable();

            modelBuilder.Entity<CatalogItem>(entity =>
            {
                entity.ToTable("catalog_items");
                entity.Property(i => i.Id).HasColumnName("id");
                entity.Property(i => i.Title).HasColumnName("title");
                entity.Property(i => i.TitleSearch).HasColumnName("title_search");
                entity.HasNormalizedSearchKey(
                    i => i.Title,
                    i => i.TitleSearch,
                    "latin_norm_v1",
                    functionSchema: "headless"
                );
            });
        }
    }

    private sealed class Article
    {
        public int Id { get; set; }

        public string? Title { get; set; }
    }

    private sealed class ArticlesDbContext(DbContextOptions<ArticlesDbContext> options) : DbContext(options)
    {
        public DbSet<Article> Articles => Set<Article>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Article>(entity =>
            {
                entity.ToTable("articles");
                entity.Property(a => a.Id).HasColumnName("id");
                entity.Property(a => a.Title).HasColumnName("title");
                entity.HasTrigramIndex(a => a.Title).HasDatabaseName("ix_articles_title");
            });
        }
    }
}
