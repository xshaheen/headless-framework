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

        script.Should().Contain("[TenantId] nvarchar(41) COLLATE Latin1_General_100_BIN2 NULL");
        script.Should().Contain("[ProviderKey] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL");
        script.Should().Contain("[TenantId] nvarchar(41) COLLATE Latin1_General_100_BIN2 NOT NULL");
        script
            .Should()
            .Contain("[PK_PermissionGrantScopes] PRIMARY KEY NONCLUSTERED ([TenantId], [ProviderName], [ProviderKey])");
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
    public async Task should_accept_manual_mapping_that_inherits_the_required_model_collation()
    {
        using var host = _CreateHost<BinaryDefaultPermissionsDbContext>();

        await host.StartAsync(AbortToken);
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
