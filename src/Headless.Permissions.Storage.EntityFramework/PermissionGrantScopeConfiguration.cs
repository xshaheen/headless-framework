// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Internal;
using Headless.Hosting;
using Headless.Permissions.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Permissions;

/// <summary>
/// EF Core configuration for <see cref="PermissionGrantScope"/>. The key columns take the lengths of the grants table's
/// columns, so every scope that fits there fits here.
/// </summary>
/// <param name="options">Storage options that supply the table name, schema, and column lengths.</param>
/// <param name="style">The naming style of the database the model targets.</param>
internal sealed class PermissionGrantScopeConfiguration(PermissionsStorageOptions options, StorageNamingStyle style)
    : IEntityTypeConfiguration<PermissionGrantScope>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<PermissionGrantScope> b)
    {
        var table = options.ResolvePermissionGrantScopesTableName(style);

        b.ToTable(table, options.Schema);
        b.HasKey(x => new
            {
                x.TenantId,
                x.ProviderName,
                x.ProviderKey,
            })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, table))
            .IsNonclusteredOnSqlServer();
        b.Property(x => x.TenantId).HasMaxLength(options.PermissionGrantsTenantIdMaxLength);
        b.Property(x => x.ProviderName).HasMaxLength(options.PermissionGrantsProviderNameMaxLength);
        b.Property(x => x.ProviderKey).HasMaxLength(options.PermissionGrantsProviderKeyMaxLength);

        b.ApplyColumnNaming(style);
    }
}
