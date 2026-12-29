// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class SqlServerSettingsEntityFrameworkModelTests : TestBase
{
    [Fact]
    public async Task should_accept_automatic_mapping_and_emit_binary_collation_for_setting_provider_keys()
    {
        using var host = _CreateHost<SettingsDbContext>();

        await host.StartAsync(AbortToken);
        var factory = host.Services.GetRequiredService<IDbContextFactory<SettingsDbContext>>();
        await using var context = await factory.CreateDbContextAsync(AbortToken);

        var script = context.Database.GenerateCreateScript();

        var settingValues = _ExtractCreateTable(script, "SettingValues");
        settingValues.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        settingValues.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        settingValues.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL");

        var settingValueScopes = _ExtractCreateTable(script, "SettingValueScopes");
        settingValueScopes.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        settingValueScopes.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        settingValueScopes
            .Should()
            .Contain("[PK_SettingValueScopes] PRIMARY KEY NONCLUSTERED ([ProviderName], [ProviderKey])");

        var settingDefinitions = _ExtractCreateTable(script, "SettingDefinitions");
        settingDefinitions.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
    }

    [Fact]
    public async Task should_reject_manual_mapping_without_binary_collation_on_names_at_startup()
    {
        using var host = _CreateHost<ProviderKeyOnlySettingsDbContext>();

        var start = () => host.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*SettingValueRecord.Name*ConfigureHeadlessSettings(this)*");
    }

    [Fact]
    public async Task should_reject_manual_mapping_without_binary_collation_at_startup()
    {
        using var host = _CreateHost<ManualSettingsDbContext>();

        var start = () => host.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*SettingValueRecord.ProviderKey*ConfigureHeadlessSettings(this)*");
    }

    [Fact]
    public async Task should_accept_manual_mapping_that_inherits_the_required_model_collation()
    {
        using var host = _CreateHost<BinaryDefaultSettingsDbContext>();

        await host.StartAsync(AbortToken);
    }

    [Fact]
    public async Task should_accept_a_scope_entity_without_binary_collation()
    {
        // Keys that differ only in case then share a lock row, which makes writers wait longer but loses nothing.
        using var host = _CreateHost<BinaryValuesOnlySettingsDbContext>();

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
        builder.Services.AddHeadlessSettings(setup => setup.UseEntityFramework<TContext>());
        builder.Services.AddDbContextFactory<TContext>(options =>
            options.UseSqlServer("Server=localhost;Database=SettingsModel")
        );

        return builder.Build();
    }

    private sealed class SettingsDbContext(DbContextOptions<SettingsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(this);
        }
    }

    private sealed class ManualSettingsDbContext(DbContextOptions<ManualSettingsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(new SettingsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }

    private sealed class ProviderKeyOnlySettingsDbContext(DbContextOptions<ProviderKeyOnlySettingsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(new SettingsStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<SettingValueRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryValuesOnlySettingsDbContext(DbContextOptions<BinaryValuesOnlySettingsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(new SettingsStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<SettingValueRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder.Entity<SettingValueRecord>().Property(x => x.Name).UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<SettingValueRecord>()
                .Property(x => x.ProviderName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<SettingDefinitionRecord>()
                .Property(x => x.Name)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryDefaultSettingsDbContext(DbContextOptions<BinaryDefaultSettingsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCollation("Latin1_General_100_BIN2");
            modelBuilder.ConfigureHeadlessSettings(new SettingsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
