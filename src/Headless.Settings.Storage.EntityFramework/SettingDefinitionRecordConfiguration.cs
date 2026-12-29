// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Settings.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Settings;

/// <summary>
/// EF Core configuration for <see cref="SettingDefinitionRecord"/>, mapping the entity to the
/// table and schema specified by <see cref="SettingsStorageOptions"/> and enforcing column
/// length constraints and a unique index on <c>Name</c>.
/// </summary>
/// <param name="options">Storage options that supply the table name, schema, and column lengths.</param>
/// <param name="style">The naming style of the database the model targets.</param>
internal sealed class SettingDefinitionRecordConfiguration(SettingsStorageOptions options, StorageNamingStyle style)
    : IEntityTypeConfiguration<SettingDefinitionRecord>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<SettingDefinitionRecord> b)
    {
        var table = options.ResolveSettingDefinitionsTableName(style);

        b.ToTable(table, options.Schema);
        b.TryConfigureExtraProperties();
        b.HasKey(x => x.Id).HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));

        b.Property(x => x.Name).HasMaxLength(options.SettingDefinitionsNameMaxLength).IsRequired();
        b.Property(x => x.DisplayName).HasMaxLength(options.SettingDefinitionsDisplayNameMaxLength).IsRequired();
        b.Property(x => x.Description).HasMaxLength(options.SettingDefinitionsDescriptionMaxLength);
        b.Property(x => x.DefaultValue).HasMaxLength(options.SettingDefinitionsDefaultValueMaxLength);
        b.Property(x => x.Providers).HasMaxLength(options.SettingDefinitionsProvidersMaxLength);

        // Without a default, a migration that adds the column gives saved rows 0, which is no level, so nothing could hold
        // a value for them. The database default also matches the PostgreSQL and SQL Server stores.
        b.Property(x => x.Scope).HasDefaultValue(SettingScope.User).HasSentinel(default);

        b.HasIndex(x => new { x.Name })
            .IsUnique()
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, SettingsStorageNames.DefinitionsByName));
        b.ApplyColumnNaming(style);
    }
}
