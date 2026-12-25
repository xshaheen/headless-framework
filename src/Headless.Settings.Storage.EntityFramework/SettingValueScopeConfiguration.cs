// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Internal;
using Headless.Hosting;
using Headless.Settings.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Settings;

/// <summary>
/// EF Core configuration for <see cref="SettingValueScope"/>. The key columns take the lengths of the values table's
/// columns, so every scope that fits there fits here.
/// </summary>
/// <param name="options">Storage options that supply the table name, schema, and column lengths.</param>
/// <param name="style">The naming style of the database the model targets.</param>
internal sealed class SettingValueScopeConfiguration(SettingsStorageOptions options, StorageNamingStyle style)
    : IEntityTypeConfiguration<SettingValueScope>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<SettingValueScope> b)
    {
        var table = options.ResolveSettingValueScopesTableName(style);

        b.ToTable(table, options.Schema);
        b.HasKey(x => new { x.ProviderName, x.ProviderKey })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, table))
            .IsNonclusteredOnSqlServer();
        b.Property(x => x.ProviderName).HasMaxLength(options.SettingValuesProviderNameMaxLength);
        b.Property(x => x.ProviderKey).HasMaxLength(options.SettingValuesProviderKeyMaxLength);

        b.ApplyColumnNaming(style);
    }
}
