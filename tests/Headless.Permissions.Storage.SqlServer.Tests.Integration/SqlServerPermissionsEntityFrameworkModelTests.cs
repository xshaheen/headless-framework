// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class SqlServerPermissionsEntityFrameworkModelTests : TestBase
{
    [Fact]
    public void should_emit_binary_collation_for_grant_tenant_ids_and_provider_keys()
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var options = new DbContextOptionsBuilder<PermissionsDbContext>()
            .UseSqlServer("Server=localhost;Database=PermissionsModel")
            .UseApplicationServiceProvider(services)
            .Options;
        using var context = new PermissionsDbContext(options);

        var script = context.Database.GenerateCreateScript();

        var grants = _ExtractCreateTable(script, "PermissionGrants");
        grants.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        grants.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        grants.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        grants.Should().Contain("[TenantId] nvarchar(41) COLLATE Latin1_General_100_BIN2 NULL");

        var scopes = _ExtractCreateTable(script, "PermissionGrantScopes");
        scopes.Should().Contain("[TenantId] nvarchar(41) COLLATE Latin1_General_100_BIN2 NOT NULL");
        scopes.Should().Contain("[ProviderName] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        scopes.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        scopes
            .Should()
            .Contain("[PK_PermissionGrantScopes] PRIMARY KEY NONCLUSTERED ([TenantId], [ProviderName], [ProviderKey])");

        var definitions = _ExtractCreateTable(script, "PermissionDefinitions");
        definitions.Should().Contain("[GroupName] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        definitions.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
        definitions.Should().Contain("[ParentName] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL");

        var groups = _ExtractCreateTable(script, "PermissionGroupDefinitions");
        groups.Should().Contain("[Name] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL");
    }

    [Fact]
    public async Task should_accept_automatic_mapping_at_startup()
    {
        using var host = _CreateHost<PermissionsDbContext>();

        await host.StartAsync(AbortToken);
    }

    [Fact]
    public async Task should_reject_manual_mapping_without_binary_provider_key_collation_at_startup()
    {
        using var host = _CreateHost<TenantOnlyPermissionsDbContext>();

        var start = () => host.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "*Latin1_General_100_BIN2*PermissionGrantRecord.ProviderKey*ConfigureHeadlessPermissions(this)*"
            );
    }

    [Fact]
    public async Task should_reject_manual_mapping_without_binary_collation_on_names_at_startup()
    {
        using var host = _CreateHost<TenantAndProviderKeyOnlyPermissionsDbContext>();

        var start = () => host.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*PermissionGrantRecord.Name*ConfigureHeadlessPermissions(this)*");
    }

    [Fact]
    public async Task should_accept_manual_mapping_that_inherits_the_required_model_collation()
    {
        using var host = _CreateHost<BinaryDefaultPermissionsDbContext>();

        await host.StartAsync(AbortToken);
    }

    [Fact]
    public async Task should_accept_a_scope_entity_without_binary_collation()
    {
        using var host = _CreateHost<BinaryGrantsAndDefinitionsOnlyPermissionsDbContext>();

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
        builder.Services.AddHeadlessPermissions(setup => setup.UseEntityFramework<TContext>());
        builder.Services.AddDbContextFactory<TContext>(options =>
            options.UseSqlServer("Server=localhost;Database=PermissionsModel")
        );

        return builder.Build();
    }

    private sealed class TenantOnlyPermissionsDbContext(DbContextOptions<TenantOnlyPermissionsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.TenantId)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class TenantAndProviderKeyOnlyPermissionsDbContext(
        DbContextOptions<TenantAndProviderKeyOnlyPermissionsDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.TenantId)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryGrantsAndDefinitionsOnlyPermissionsDbContext(
        DbContextOptions<BinaryGrantsAndDefinitionsOnlyPermissionsDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.TenantId)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.ProviderKey)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder.Entity<PermissionGrantRecord>().Property(x => x.Name).UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionGrantRecord>()
                .Property(x => x.ProviderName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionDefinitionRecord>()
                .Property(x => x.GroupName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionDefinitionRecord>()
                .Property(x => x.Name)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionDefinitionRecord>()
                .Property(x => x.ParentName)
                .UseCollation("Latin1_General_100_BIN2");
            modelBuilder
                .Entity<PermissionGroupDefinitionRecord>()
                .Property(x => x.Name)
                .UseCollation("Latin1_General_100_BIN2");
        }
    }

    private sealed class BinaryDefaultPermissionsDbContext(DbContextOptions<BinaryDefaultPermissionsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCollation("Latin1_General_100_BIN2");
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }

    private sealed class PermissionsDbContext(DbContextOptions<PermissionsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(this);
        }
    }
}
