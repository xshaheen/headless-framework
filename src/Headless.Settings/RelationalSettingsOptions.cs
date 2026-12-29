// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Sql;

namespace Headless.Settings;

/// <summary>Connection and command options every relational settings storage provider shares.</summary>
public abstract class RelationalSettingsOptions
{
    /// <summary>Gets or sets the connection string used to open connections for DDL and DML operations. Required.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the timeout applied to every command this provider runs, rounded up to whole seconds. Default: 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);

    internal virtual bool HasExternalConnection => false;

    internal virtual DbConnection CreateConnection(ISqlDialect dialect) => dialect.CreateConnection(ConnectionString);
}

internal abstract class RelationalSettingsOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalSettingsOptions
{
    protected RelationalSettingsOptionsValidator()
    {
        RuleFor(x => x.ConnectionString).NotEmpty().When(static x => !x.HasExternalConnection);
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromSeconds(int.MaxValue));
    }
}

/// <summary>Validates <see cref="SettingsStorageOptions"/> for a relational provider's identifier rules.</summary>
internal sealed class RelationalSettingsStorageOptionsValidator : AbstractValidator<SettingsStorageOptions>
{
    public RelationalSettingsStorageOptionsValidator(StorageProvider provider)
    {
        // Every provider measures derived names against PostgreSQL's limit, so a table name valid on one database
        // stays valid on the others.
        RuleFor(x => x.Schema).IsValidIdentifierFor(provider);
        RuleFor(x => x.SettingValuesTableName)
            .IsValidIdentifierFor(provider)
            .FitsDerivedPostgreSqlNames(SettingsStorageNames.ValuesIndexes)
            .When(x => x.SettingValuesTableName is not null);
        RuleFor(x => x.SettingDefinitionsTableName)
            .IsValidIdentifierFor(provider)
            .FitsDerivedPostgreSqlNames(SettingsStorageNames.DefinitionsIndexes)
            .When(x => x.SettingDefinitionsTableName is not null);
        RuleFor(x => x.SettingValueScopesTableName)
            .IsValidIdentifierFor(provider)
            .FitsDerivedPostgreSqlNames()
            .When(x => x.SettingValueScopesTableName is not null);
        this.AddColumnLengthRules();
    }
}
