// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;

namespace Headless.Permissions;

/// <summary>
/// Shared storage configuration for the Headless Permissions system. Applied to whichever storage
/// provider is registered (EF Core, PostgreSQL raw-DDL, or SQL Server raw-DDL).
/// </summary>
[ConfigurationSchema(SectionPath)]
public sealed class PermissionsStorageOptions
{
    /// <summary>The canonical configuration section path for permissions storage options (<c>Headless:Permissions:Storage</c>).</summary>
    public const string SectionPath = "Headless:Permissions:Storage";

    /// <summary>
    /// Database schema that contains all permissions tables. Defaults to
    /// <see cref="HeadlessStorageDefaults.Schema"/> (<c>"headless"</c>), the schema every Headless feature shares.
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;

    /// <summary>
    /// Table name for permission grant records. Default: <see langword="null"/>, which uses the database's
    /// conventional name: <c>permission_grants</c> on PostgreSQL, <c>PermissionGrants</c> elsewhere. A configured
    /// name is used verbatim, and the table's key and index names derive from it.
    /// </summary>
    public string? PermissionGrantsTableName { get; set; }

    /// <summary>
    /// Table name for static permission definition records. Default: <see langword="null"/>, which uses the
    /// database's conventional name: <c>permission_definitions</c> on PostgreSQL, <c>PermissionDefinitions</c>
    /// elsewhere. A configured name is used verbatim.
    /// </summary>
    public string? PermissionDefinitionsTableName { get; set; }

    /// <summary>
    /// Table name for permission group definition records. Default: <see langword="null"/>, which uses the
    /// database's conventional name: <c>permission_group_definitions</c> on PostgreSQL,
    /// <c>PermissionGroupDefinitions</c> elsewhere. A configured name is used verbatim.
    /// </summary>
    public string? PermissionGroupDefinitionsTableName { get; set; }

    /// <summary>
    /// Table name for the lock rows, one for each tenant and target a grant was written to. Default:
    /// <see langword="null"/>, which uses the database's conventional name: <c>permission_grant_scopes</c> on
    /// PostgreSQL, <c>PermissionGrantScopes</c> elsewhere. A configured name is used verbatim. Its key columns take the
    /// lengths of the grants table's <c>TenantId</c>, <c>ProviderName</c>, and <c>ProviderKey</c> columns.
    /// </summary>
    public string? PermissionGrantScopesTableName { get; set; }

    /// <summary>
    /// Maximum length of the grants table's <c>Name</c> column. Default:
    /// <see cref="PermissionGrantRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    /// <remarks>
    /// Every <c>MaxLength</c> option sizes a column when the table is created, the EF Core model, and the lookup
    /// parameters of the raw providers. A table that already exists keeps its width until the application's own
    /// migration alters it, so change the option and the column together.
    /// </remarks>
    public int PermissionGrantsNameMaxLength { get; set; } = PermissionGrantRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the <c>ProviderName</c> column in the grants and scopes tables. Default:
    /// <see cref="PermissionGrantRecordConstants.ProviderNameMaxLength"/> (64).
    /// </summary>
    public int PermissionGrantsProviderNameMaxLength { get; set; } =
        PermissionGrantRecordConstants.ProviderNameMaxLength;

    /// <summary>
    /// Maximum length of the <c>ProviderKey</c> column in the grants and scopes tables, the subject a grant applies to. Default:
    /// <see cref="PermissionGrantRecordConstants.ProviderKeyMaxLength"/> (64). Raise it when the application's
    /// provider keys are longer, such as a key composed of two identifiers.
    /// </summary>
    public int PermissionGrantsProviderKeyMaxLength { get; set; } = PermissionGrantRecordConstants.ProviderKeyMaxLength;

    /// <summary>
    /// Maximum length of the <c>TenantId</c> column in the grants and scopes tables. Default:
    /// <see cref="PermissionGrantRecordConstants.TenantIdMaxLength"/> (41).
    /// </summary>
    public int PermissionGrantsTenantIdMaxLength { get; set; } = PermissionGrantRecordConstants.TenantIdMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>Name</c> and <c>ParentName</c> columns. Default:
    /// <see cref="PermissionDefinitionRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    public int PermissionDefinitionsNameMaxLength { get; set; } = PermissionDefinitionRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>DisplayName</c> column. Default:
    /// <see cref="PermissionDefinitionRecordConstants.DisplayNameMaxLength"/> (256).
    /// </summary>
    public int PermissionDefinitionsDisplayNameMaxLength { get; set; } =
        PermissionDefinitionRecordConstants.DisplayNameMaxLength;

    /// <summary>
    /// Maximum length of the definitions table's <c>Providers</c> column, the comma-joined provider names. Default:
    /// <see cref="PermissionDefinitionRecordConstants.ProvidersMaxLength"/> (128).
    /// </summary>
    public int PermissionDefinitionsProvidersMaxLength { get; set; } =
        PermissionDefinitionRecordConstants.ProvidersMaxLength;

    /// <summary>
    /// Maximum length of a group name: the group definitions table's <c>Name</c> column and the definitions table's
    /// <c>GroupName</c> column. Default: <see cref="PermissionGroupDefinitionRecordConstants.NameMaxLength"/> (128).
    /// </summary>
    public int PermissionGroupDefinitionsNameMaxLength { get; set; } =
        PermissionGroupDefinitionRecordConstants.NameMaxLength;

    /// <summary>
    /// Maximum length of the group definitions table's <c>DisplayName</c> column. Default:
    /// <see cref="PermissionGroupDefinitionRecordConstants.DisplayNameMaxLength"/> (256).
    /// </summary>
    public int PermissionGroupDefinitionsDisplayNameMaxLength { get; set; } =
        PermissionGroupDefinitionRecordConstants.DisplayNameMaxLength;

    /// <summary>Returns the permission grants table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolvePermissionGrantsTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(PermissionGrantsTableName, style, "PermissionGrants");
    }

    /// <summary>Returns the permission definitions table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolvePermissionDefinitionsTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(PermissionDefinitionsTableName, style, "PermissionDefinitions");
    }

    /// <summary>Returns the permission group definitions table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolvePermissionGroupDefinitionsTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(PermissionGroupDefinitionsTableName, style, "PermissionGroupDefinitions");
    }

    /// <summary>Returns the permission grant scopes table name to use on a database with <paramref name="style"/>.</summary>
    /// <param name="style">The naming style of the target database.</param>
    /// <returns>The configured name, or the conventional default for <paramref name="style"/>.</returns>
    public string ResolvePermissionGrantScopesTableName(StorageNamingStyle style)
    {
        return HeadlessStorageNaming.Resolve(PermissionGrantScopesTableName, style, "PermissionGrantScopes");
    }
}

/// <summary>The column-length rules every permissions storage validator applies, relational and EF Core alike.</summary>
internal static class PermissionsStorageOptionsRules
{
    /// <summary>
    /// The widest sized <c>nvarchar</c> SQL Server accepts. Every provider applies it, so one configuration stays
    /// valid on each database.
    /// </summary>
    private const int _ColumnMaxLength = 4000;

    /// <summary>The option that sets the length of each key column of the scopes table, in primary-key order.</summary>
    public static readonly string[] ScopeLengthOptions =
    [
        $"{nameof(PermissionsStorageOptions)}.{nameof(PermissionsStorageOptions.PermissionGrantsTenantIdMaxLength)}",
        $"{nameof(PermissionsStorageOptions)}.{nameof(PermissionsStorageOptions.PermissionGrantsProviderNameMaxLength)}",
        $"{nameof(PermissionsStorageOptions)}.{nameof(PermissionsStorageOptions.PermissionGrantsProviderKeyMaxLength)}",
    ];

    public static void AddColumnLengthRules(this AbstractValidator<PermissionsStorageOptions> validator)
    {
        validator.RuleFor(x => x.PermissionGrantsNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionGrantsProviderNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionGrantsProviderKeyMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionGrantsTenantIdMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionDefinitionsNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionDefinitionsDisplayNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionDefinitionsProvidersMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionGroupDefinitionsNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);
        validator.RuleFor(x => x.PermissionGroupDefinitionsDisplayNameMaxLength).InclusiveBetween(1, _ColumnMaxLength);

        // Each rule covers the widest index on its columns; the narrower indexes over a subset follow from it.
        validator.AddSqlServerIndexKeyRule(
            "PermissionGrants (TenantId, Name, ProviderName, ProviderKey)",
            x => x.PermissionGrantsTenantIdMaxLength,
            x => x.PermissionGrantsNameMaxLength,
            x => x.PermissionGrantsProviderNameMaxLength,
            x => x.PermissionGrantsProviderKeyMaxLength
        );
        validator.AddSqlServerIndexKeyRule("PermissionDefinitions (Name)", x => x.PermissionDefinitionsNameMaxLength);
        validator.AddSqlServerIndexKeyRule(
            "PermissionGroupDefinitions (Name) and PermissionDefinitions (GroupName)",
            x => x.PermissionGroupDefinitionsNameMaxLength
        );
    }
}
