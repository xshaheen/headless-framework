// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Features;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class SqlServerFeaturesEntityFrameworkModelTests : TestBase
{
    [Fact]
    public async Task should_accept_automatic_mapping_and_emit_binary_collation_for_ordinal_feature_columns()
    {
        using var host = _CreateHost<FeaturesDbContext>();

        await host.StartAsync(AbortToken);
        var factory = host.Services.GetRequiredService<IDbContextFactory<FeaturesDbContext>>();
        await using var context = await factory.CreateDbContextAsync(AbortToken);

        var script = context.Database.GenerateCreateScript();

        var featureValues = _ExtractCreateTable(script, "FeatureValues");
        featureValues.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        featureValues.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        featureValues.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL");

        var featureValueScopes = _ExtractCreateTable(script, "FeatureValueScopes");
        featureValueScopes.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        featureValueScopes.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        featureValueScopes
            .Should()
            .Contain("[PK_FeatureValueScopes] PRIMARY KEY NONCLUSTERED ([ProviderName], [ProviderKey])");

        var featureDefinitions = _ExtractCreateTable(script, "FeatureDefinitions");
        featureDefinitions.Should().Contain("[GroupName] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        featureDefinitions.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");

        var featureGroupDefinitions = _ExtractCreateTable(script, "FeatureGroupDefinitions");
        featureGroupDefinitions.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
    }

    [Fact]
    public async Task should_reject_manual_mapping_without_binary_collation_on_names_at_startup()
    {
        using var host = _CreateHost<ProviderKeyOnlyFeaturesDbContext>();

        var start = () => host.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*FeatureValueRecord.Name*ConfigureHeadlessFeatures(this)*");
    }

    [Fact]
    public async Task should_accept_manual_mapping_that_inherits_the_required_model_collation()
    {
        using var host = _CreateHost<BinaryDefaultFeaturesDbContext>();

        await host.StartAsync(AbortToken);
    }

    [Fact]
    public async Task should_accept_a_scope_entity_without_binary_collation()
    {
        using var host = _CreateHost<BinaryValuesAndDefinitionsOnlyFeaturesDbContext>();

        await host.StartAsync(AbortToken);
    }

    private static string _ExtractCreateTable(string script, string tableName)
    {
        var normalized = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        var marker = $"CREATE TABLE [headless].[{tableName}] (";
        var start = normalized.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"script should define {tableName}");

        var end = normalized.IndexOf("\n);", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start, $"{tableName} CREATE TABLE statement should terminate");

        return normalized[start..(end + 3)];
    }

    private static IHost _CreateHost<TContext>()
        where TContext : DbContext
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddHeadlessFeatures(setup => setup.UseEntityFramework<TContext>());
        builder.Services.AddDbContextFactory<TContext>(options =>
            options.UseSqlServer("Server=localhost;Database=FeaturesModel")
        );

        return builder.Build();
    }

    private sealed class FeaturesDbContext(DbContextOptions<FeaturesDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(this);
        }
    }

    private sealed class ProviderKeyOnlyFeaturesDbContext(DbContextOptions<ProviderKeyOnlyFeaturesDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(new FeaturesStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<FeatureValueRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryValuesAndDefinitionsOnlyFeaturesDbContext(
        DbContextOptions<BinaryValuesAndDefinitionsOnlyFeaturesDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(new FeaturesStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<FeatureValueRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder.Entity<FeatureValueRecord>().Property(x => x.Name).UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<FeatureValueRecord>()
                .Property(x => x.ProviderName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<FeatureDefinitionRecord>()
                .Property(x => x.GroupName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<FeatureDefinitionRecord>()
                .Property(x => x.Name)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<FeatureGroupDefinitionRecord>()
                .Property(x => x.Name)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryDefaultFeaturesDbContext(DbContextOptions<BinaryDefaultFeaturesDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCollation("Latin1_General_100_BIN2");
            modelBuilder.ConfigureHeadlessFeatures(new FeaturesStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
