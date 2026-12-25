// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Internal;
using Headless.Features.Internal;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Features;

/// <summary>
/// EF Core configuration for <see cref="FeatureValueScope"/>. The key columns take the lengths of the values table's
/// columns, so every scope that fits there fits here.
/// </summary>
/// <param name="options">Storage options that supply the table name, schema, and column lengths.</param>
/// <param name="style">The naming style of the database the model targets.</param>
internal sealed class FeatureValueScopeConfiguration(FeaturesStorageOptions options, StorageNamingStyle style)
    : IEntityTypeConfiguration<FeatureValueScope>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<FeatureValueScope> b)
    {
        var table = options.ResolveFeatureValueScopesTableName(style);

        b.ToTable(table, options.Schema);
        b.HasKey(x => new { x.ProviderName, x.ProviderKey })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, table))
            .IsNonclusteredOnSqlServer();
        b.Property(x => x.ProviderName).HasMaxLength(options.FeatureValuesProviderNameMaxLength);
        b.Property(x => x.ProviderKey).HasMaxLength(options.FeatureValuesProviderKeyMaxLength);

        b.ApplyColumnNaming(style);
    }
}
