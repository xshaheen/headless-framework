// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Primitives;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlSearchFixture>]
public sealed class LocalizedTextSearchIntegrationTests(PostgreSqlSearchFixture fixture) : TestBase
{
    [Fact]
    public async Task should_provision_immutable_localized_text_function_and_verify_readiness()
    {
        var connectionString = await fixture.CreateDatabaseAsync(AbortToken);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString).AddLocalizedTextSearch());
        using var host = builder.Build();

        // Fails readiness before provisioning
        var beforeAct = () =>
            PostgreSqlSearch.EnsureReadyAsync(
                connectionString,
                o =>
                {
                    o.RequireTrigrams = false;
                    o.RequireLocalizedTextSearch();
                },
                AbortToken
            );
        await beforeAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*localized_text_v1*");

        // Provision twice (idempotent)
        await host.Services.ProvisionResourcesAsync(AbortToken);
        await host.Services.ProvisionResourcesAsync(AbortToken);

        await PostgreSqlSearch.EnsureReadyAsync(
            connectionString,
            o =>
            {
                o.RequireTrigrams = false;
                o.RequireLocalizedTextSearch();
            },
            AbortToken
        );

        // When localized_text_v1(jsonb) exists and pg_trgm is missing, the diagnostic names pg_trgm, not localized_text_v1.
        var missingTrgmAct = () =>
            PostgreSqlSearch.EnsureReadyAsync(
                connectionString,
                o =>
                {
                    o.RequireTrigrams = true;
                    o.RequireLocalizedTextSearch();
                },
                AbortToken
            );
        await missingTrgmAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*pg_trgm*");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        await using var metaCmd = new NpgsqlCommand(
            """
            SELECT p.provolatile::text, p.proparallel::text, p.proisstrict
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'headless' AND p.proname = 'localized_text_v1'
            """,
            connection
        );
        await using var reader = await metaCmd.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();
        reader.GetString(0).Should().Be("i", "IMMUTABLE");
        reader.GetString(1).Should().Be("s", "PARALLEL SAFE");
        reader.GetBoolean(2).Should().BeTrue("STRICT");
        await reader.DisposeAsync();

        // Edge cases: empty object, blank values, non-object JSONB, and NULL
        await using var edgeCmd = new NpgsqlCommand(
            """
            SELECT
                "headless".localized_text_v1('{}'::jsonb),
                "headless".localized_text_v1('{"ar":"   ","en":"  Cairo  "}'::jsonb),
                "headless".localized_text_v1('["a","b"]'::jsonb),
                "headless".localized_text_v1(NULL::jsonb)
            """,
            connection
        );
        await using var edgeReader = await edgeCmd.ExecuteReaderAsync(AbortToken);
        (await edgeReader.ReadAsync(AbortToken)).Should().BeTrue();
        edgeReader.GetString(0).Should().BeEmpty();
        edgeReader.GetString(1).Should().Be("Cairo");
        edgeReader.GetString(2).Should().BeEmpty();
        edgeReader.IsDBNull(3).Should().BeTrue();
    }

    [Fact]
    public async Task should_search_localized_text_jsonb_columns_via_generated_arabic_and_trigram_keys()
    {
        var connectionString = await fixture.CreateDatabaseAsync(AbortToken);
        var thresholdCs = PostgreSqlSearch.WithWordSimilarityThreshold(connectionString);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessSearch(setup =>
            setup.UsePostgreSql(connectionString).AddArabicSearch().AddLocalizedTextSearch()
        );
        builder.Services.AddHeadlessDbContext<LocalizedSearchDbContext>(options => options.UseNpgsql(thresholdCs));
        using var host = builder.Build();

        await host.Services.ProvisionResourcesAsync(AbortToken);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LocalizedSearchDbContext>();
            var creator = db.Database.GetService<IRelationalDatabaseCreator>();
            await creator.CreateTablesAsync(AbortToken);

            db.Cities.AddRange(
                new City
                {
                    Id = Guid.NewGuid(),
                    Code = "cairo",
                    Name = LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo")),
                },
                new City
                {
                    Id = Guid.NewGuid(),
                    Code = "ahmad",
                    Name = LocalizedText.Create(("ar", "أحمد علي"), ("en", "Ahmad Ali")),
                },
                new City
                {
                    Id = Guid.NewGuid(),
                    Code = "empty",
                    Name = null,
                }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LocalizedSearchDbContext>();

            // Arabic normalization search over generated ar_norm_v1(localized_text_v1("Name"))
            var byTehMarbutaFold = await db
                .Cities.WhereArabicSearchMatches(c => c.NameArabicSearch, "القاهره")
                .Select(c => c.Code)
                .ToListAsync(AbortToken);
            byTehMarbutaFold.Should().Equal("cairo");

            var byAlefFold = await db
                .Cities.WhereArabicSearchMatches(c => c.NameArabicSearch, "احمد")
                .Select(c => c.Code)
                .ToListAsync(AbortToken);
            byAlefFold.Should().Equal("ahmad");

            // English match in the exact same generated key
            var byEnglish = await db
                .Cities.WhereArabicSearchMatches(c => c.NameArabicSearch, "CAIRO")
                .Select(c => c.Code)
                .ToListAsync(AbortToken);
            byEnglish.Should().Equal("cairo");

            // Word-similarity typo tolerance + ranking
            var fuzzy = await db
                .Cities.WhereArabicSearchMatches(c => c.NameArabicSearch, "Cair", SearchMatchMode.WordSimilarity)
                .OrderByArabicSearchRank(c => c.NameArabicSearch, "Cair")
                .ThenBy(c => c.Code)
                .Select(c => c.Code)
                .ToListAsync(AbortToken);
            fuzzy.Should().Equal("cairo");

            // Language-agnostic trigram key over localized_text_v1("Name")
            var rawTrigram = await db
                .Cities.WhereTrigramMatches(c => c.NameRawSearch, "cairo")
                .Select(c => c.Code)
                .ToListAsync(AbortToken);
            rawTrigram.Should().Equal("cairo");

            // Blank / punctuation-only terms match nothing
            (await db.Cities.WhereArabicSearchMatches(c => c.NameArabicSearch, "!!!").ToListAsync(AbortToken))
                .Should()
                .BeEmpty();
        }
    }

    private sealed class LocalizedSearchDbContext(DbContextOptions<LocalizedSearchDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<City> Cities => Set<City>();

        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.HasHeadlessArabicSearch(ArabicSearchVersion.V1);

            modelBuilder.Entity<City>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Code).HasMaxLength(64).IsRequired();
                entity.HasArabicSearchKey(x => x.Name, x => x.NameArabicSearch);
                entity.HasLocalizedTextSearchKey(x => x.Name, x => x.NameRawSearch);
            });
        }
    }

    private sealed class City : Entity<Guid>
    {
        public required string Code { get; init; }

        public LocalizedText? Name { get; set; }

        public string? NameArabicSearch { get; private set; }

        public string? NameRawSearch { get; private set; }
    }
}
