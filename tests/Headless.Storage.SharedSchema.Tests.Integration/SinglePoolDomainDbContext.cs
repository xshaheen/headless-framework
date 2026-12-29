// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Features;
using Headless.Permissions;
using Headless.Settings;
using Microsoft.EntityFrameworkCore;

namespace Tests;

internal sealed class SinglePoolDomainItem
{
    public Guid Id { get; set; }

    public required string Code { get; init; }
}

internal sealed class SinglePoolDomainDbContext(DbContextOptions<SinglePoolDomainDbContext> options)
    : HeadlessDbContext(options)
{
    public override string? DefaultSchema => null;

    public DbSet<SinglePoolDomainItem> Items => Set<SinglePoolDomainItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<SinglePoolDomainItem>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Code).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => x.Code).IsUnique();
        });
    }
}

internal sealed class SinglePoolSettingDefinitionProvider : ISettingDefinitionProvider
{
    public static readonly Setting<string?> MarkerSetting = new("SinglePool.Marker", SettingScope.Tenant);

    public void Define(ISettingDefinitionContext context)
    {
        context.Add(MarkerSetting, defaultValue: null);
    }
}

internal sealed class SinglePoolPermissionDefinitionProvider : IPermissionDefinitionProvider
{
    public static readonly Permission MarkerPermission = new("SinglePool.Execute");

    public void Define(IPermissionDefinitionContext context)
    {
        var group = context.AddGroup("SinglePool");
        group.AddChild(MarkerPermission);
    }
}

internal sealed class SinglePoolFeatureDefinitionProvider : IFeatureDefinitionProvider
{
    public static readonly Feature<string?> MarkerFeature = Feature.FromRuntimeName<string?>("SinglePool.Feature");

    public void Define(IFeatureDefinitionContext context)
    {
        var group = context.AddGroup("SinglePool");
        group.AddChild(MarkerFeature, defaultValue: null);
    }
}
