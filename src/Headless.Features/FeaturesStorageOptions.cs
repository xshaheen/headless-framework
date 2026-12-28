// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;

namespace Headless.Features;

/// <summary>Storage-layer configuration shared across all feature-management database providers.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class FeaturesStorageOptions
{
    /// <summary>The canonical configuration section path for features storage options (<c>Headless:Features:Storage</c>).</summary>
    public const string SectionPath = "Headless:Features:Storage";

    /// <summary>
    /// Gets or sets the database schema that contains the features tables. Default:
    /// <see cref="HeadlessStorageDefaults.Schema"/> (<c>"headless"</c>), the schema every Headless feature shares.
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;

    /// <summary>
    /// Gets or sets the name of the table that stores per-provider feature values. Default: <see langword="null"/>,
    /// which uses the database's conventional name: <c>feature_values</c> on PostgreSQL, <c>FeatureValues</c>
    /// elsewhere. A configured name is used verbatim, and the table's key and index names derive from it.
    /// </summary>
    public string? FeatureValuesTableName { get; set; }

    /// <summary>
    /// Gets or sets the name of the table that stores feature definitions. Default: <see langword="null"/>, which uses
    /// the database's conventional name: <c>feature_definitions</c> on PostgreSQL, <c>FeatureDefinitions</c>
    /// elsewhere. A configured name is used verbatim.
    /// </summary>
    public string? FeatureDefinitionsTableName { get; set; }

    /// <summary>
    /// Gets or sets the name of the table that stores feature group definitions. Default: <see langword="null"/>,
    /// which uses the database's conventional name: <c>feature_group_definitions</c> on PostgreSQL,
    /// <c>FeatureGroupDefinitions</c> elsewhere. A configured name is used verbatim.
    /// </summary>
    public string? FeatureGroupDefinitionsTableName { get; set; }

    /// <summary>
    /// Gets or sets the name of the table that holds one lock row for each scope a feature value was written to. Default:
    /// <see langword="null"/>, which uses the database's conventional name: <c>feature_value_scopes</c> on PostgreSQL,
    /// <c>FeatureValueScopes</c> elsewhere. A configured name is used verbatim. Its key columns take the lengths of the
    /// values table's <c>ProviderName</c> and <c>ProviderKey</c> columns.
    /// </summary>
    public string? FeatureValueScopesTableName { get; set; }

    /// <summary>
    /// Maximum length of the values table's <c>Name</c> column. Default: <see
    /// cref="FeatureValueRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    /// <remarks>
    /// Every <c>MaxLength</c> option sizes a column when the table is created, the EF Core model, and the lookup
    /// parameters of the raw providers. A table that already exists keeps its width until the application's own
    /// migration alters it, so change the option and the column together.
    /// </remarks>
    public int FeatureValuesNameMaxLength { get; set; } = FeatureValueRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the values table's <c>Value</c> column. Default: <see
    /// cref="FeatureValueRecordConstants.ValueMaxLength"/> (128).
    /// </summary>
    public int FeatureValuesValueMaxLength { get; set; } = FeatureValueRecordConstants.ValueMaxLength;

    /// <summary>
    /// Maximum length of the <c>ProviderName</c> column in the values and scopes tables. Default: <see
    /// cref="FeatureValueRecordConstants.ProviderNameMaxLength"/> (64).
    /// </summary>
    public int FeatureValuesProviderNameMaxLength { get; set; } = FeatureValueRecordConstants.ProviderNameMaxLength;

    /// <summary>
    /// Maximum length of the <c>ProviderKey</c> column in the values and scopes tables, the scope a value applies to. Default: <see
    /// cref="FeatureValueRecordConstants.ProviderKeyMaxLength"/> (64).
    /// </summary>
    public int FeatureValuesProviderKeyMaxLength { get; set; } = FeatureValueRecordConstants.ProviderKeyMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>Name</c> and <c>ParentName</c> columns. Default: <see
    /// cref="FeatureDefinitionRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    public int FeatureDefinitionsNameMaxLength { get; set; } = FeatureDefinitionRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>DisplayName</c> column. Default: <see
    /// cref="FeatureDefinitionRecordConstants.DisplayNameMaxLength"/> (256).
    /// </summary>
    public int FeatureDefinitionsDisplayNameMaxLength { get; set; } =
        FeatureDefinitionRecordConstants.DisplayNameMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>Description</c> column. Default: <see
    /// cref="FeatureDefinitionRecordConstants.DescriptionMaxLength"/> (256).
    /// </summary>
    public int FeatureDefinitionsDescriptionMaxLength { get; set; } =
        FeatureDefinitionRecordConstants.DescriptionMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>DefaultValue</c> column. Default: <see
    /// cref="FeatureDefinitionRecordConstants.DefaultValueMaxLength"/> (256).
    /// </summary>
    public int FeatureDefinitionsDefaultValueMaxLength { get; set; } =
        FeatureDefinitionRecordConstants.DefaultValueMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>Providers</c> column, the comma-joined provider names. Default:
    /// <see cref="FeatureDefinitionRecordConstants.ProvidersMaxLength"/> (256).
    /// </summary>
    public int FeatureDefinitionsProvidersMaxLength { get; set; } = FeatureDefinitionRecordConstants.ProvidersMaxLength;

    /// <summary>
    /// Maximum length of a group name: the group definitions table's <c>Name</c> column and the definitions table's
    /// <c>GroupName</c> column. Default: <see cref="FeatureGroupDefinitionRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    public int FeatureGroupDefinitionsNameMaxLength { get; set; } = FeatureGroupDefinitionRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the group definitions table's <c>DisplayName</c> column. Default: <see
    /// cref="FeatureGroupDefinitionRecordConstants.DisplayNameMaxLength"/> (256).
    /// </summary>
    public int FeatureGroupDefinitionsDisplayNameMaxLength { get; set; } =
        FeatureGroupDefinitionRecordConstants.DisplayNameMaxLength;

    /// <summary>Returns the feature values table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolveFeatureValuesTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(FeatureValuesTableName, style, "FeatureValues");
    }

    /// <summary>Returns the feature definitions table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolveFeatureDefinitionsTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(FeatureDefinitionsTableName, style, "FeatureDefinitions");
    }

    /// <summary>Returns the feature group definitions table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolveFeatureGroupDefinitionsTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(FeatureGroupDefinitionsTableName, style, "FeatureGroupDefinitions");
    }

    /// <summary>Returns the feature value scopes table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolveFeatureValueScopesTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(FeatureValueScopesTableName, style, "FeatureValueScopes");
    }
}

/// <summary>The column-length rules every features storage validator applies, relational and EF Core alike.</summary>
internal static class FeaturesStorageOptionsRules
{
    /// <summary>
    /// The widest sized <c>nvarchar</c> SQL Server accepts. Every provider applies it, so one configuration stays
    /// valid on each database.
    /// </summary>
    private const int _ColumnMaxLength = 4000;

    /// <summary>The option that sets the length of each key column of the scopes table, in primary-key order.</summary>
    public static readonly string[] ScopeLengthOptions =
    [
        $"{nameof(FeaturesStorageOptions)}.{nameof(FeaturesStorageOptions.FeatureValuesProviderNameMaxLength)}",
        $"{nameof(FeaturesStorageOptions)}.{nameof(FeaturesStorageOptions.FeatureValuesProviderKeyMaxLength)}",
    ];

    public static void AddColumnLengthRules(this AbstractValidator<FeaturesStorageOptions> validator)
    {
        validator.RuleFor(x => x.FeatureValuesNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureValuesValueMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureValuesProviderNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureValuesProviderKeyMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureDefinitionsNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureDefinitionsDisplayNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureDefinitionsDescriptionMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureDefinitionsDefaultValueMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureDefinitionsProvidersMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureGroupDefinitionsNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.FeatureGroupDefinitionsDisplayNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);

        // Each rule covers the widest index on its columns; the narrower indexes over a subset follow from it.
        validator.AddSqlServerIndexKeyRule(
            "FeatureValues (Name, ProviderName, ProviderKey)",
            x => x.FeatureValuesNameMaxLength,
            x => x.FeatureValuesProviderNameMaxLength,
            x => x.FeatureValuesProviderKeyMaxLength
        );
        validator.AddSqlServerIndexKeyRule("FeatureDefinitions (Name)", x => x.FeatureDefinitionsNameMaxLength);
        validator.AddSqlServerIndexKeyRule("FeatureGroupDefinitions (Name) and FeatureDefinitions (GroupName)", x =>
            x.FeatureGroupDefinitionsNameMaxLength
        );
    }
}
