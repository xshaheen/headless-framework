// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Tenancy;

/// <summary>A hand-written struct key. Its unset default holds no value.</summary>
public readonly record struct OrganizationKey(string Value);

public sealed class OrganizationKeyConverter()
    : ValueConverter<OrganizationKey, string>(key => key.Value, value => new OrganizationKey(value));

/// <summary>Defines the tenant: its key is the tenant id, and it is not tenant-owned.</summary>
public sealed class TypedOrganization
{
    public required OrganizationKey Id { get; init; }
    public string Name { get; set; } = "original";
}

/// <summary>Requires a struct tenant key that references <see cref="TypedOrganization"/>.</summary>
public sealed class TypedMember
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public OrganizationKey OrganizationId { get; set; }
    public TypedOrganization? Organization { get; set; }
    public string Code { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "original";
}

/// <summary>Holds host rows: its nullable struct tenant key keeps <see cref="IMultiTenant"/>'s nullability.</summary>
public sealed class TypedSetting : IMultiTenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public OrganizationKey? TenantId { get; set; }
    public TypedOrganization? Organization { get; set; }
    public string Name { get; set; } = "original";
    string? IMultiTenant<string?>.TenantId => TenantId?.Value;
}

/// <summary>Declares tenant ownership via <see cref="IMultiTenant{TTenantId}"/> with a required struct key.</summary>
public sealed class GenericTypedOrder : IMultiTenant<OrganizationKey>
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required OrganizationKey TenantId { get; init; }
    public TypedOrganization? Organization { get; set; }
    public string Name { get; set; } = "original";
}

/// <summary>Declares host-optional tenant ownership via <see cref="IMultiTenant{TTenantId}"/> with a nullable key.</summary>
public sealed class GenericTypedHostSetting : IMultiTenant<OrganizationKey?>
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public OrganizationKey? TenantId { get; set; }
    public TypedOrganization? Organization { get; set; }
    public string Name { get; set; } = "original";
}

/// <summary>Requires a generated class tenant key.</summary>
public sealed class TypedDocument
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AccountId? Account { get; set; }
    public string Name { get; set; } = "original";
}

public sealed class TypedTenantContext(DbContextOptions<TypedTenantContext> options) : HeadlessDbContext(options)
{
    public override string DefaultSchema => "typed_tenancy";

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<OrganizationKey>().HaveConversion<OrganizationKeyConverter>().HaveMaxLength(41);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<TypedOrganization>().ToTable("Organizations");

        var member = modelBuilder.Entity<TypedMember>();
        member.ToTable("Members");
        member.IsTenantOwned(nameof(TypedMember.OrganizationId));
        member.Property(x => x.OrganizationId).HasColumnName("tenant_key");
        member.Property(x => x.Code).HasMaxLength(100);
        member.HasIndex(x => x.Code).IsUnique().IsTenantScoped();
        member.HasOne(x => x.Organization).WithMany().HasForeignKey(x => x.OrganizationId);

        var setting = modelBuilder.Entity<TypedSetting>();
        setting.ToTable("Settings");
        setting.HasOne(x => x.Organization).WithMany().HasForeignKey(x => x.TenantId);

        var genericOrder = modelBuilder.Entity<GenericTypedOrder>();
        genericOrder.ToTable("GenericOrders");
        genericOrder.HasOne(x => x.Organization).WithMany().HasForeignKey(x => x.TenantId);

        var genericHostSetting = modelBuilder.Entity<GenericTypedHostSetting>();
        genericHostSetting.ToTable("GenericHostSettings");
        genericHostSetting.HasOne(x => x.Organization).WithMany().HasForeignKey(x => x.TenantId);

        var document = modelBuilder.Entity<TypedDocument>();
        document.ToTable("Documents");
        document.IsTenantOwned(nameof(TypedDocument.Account));
        document
            .Property(x => x.Account)
            .HasColumnName("tenant_key")
            .HasMaxLength(41)
            .HasConversion(key => (string)key!, value => new AccountId(value));
    }
}

public abstract class TypedTenantFixture(TenantDatabaseProvider provider) : TenantDatabaseFixture(provider)
{
    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddDbContext<TypedTenantContext>(ConfigureOptions);

    protected override DbContext GetContext(IServiceProvider services) =>
        services.GetRequiredService<TypedTenantContext>();
}
