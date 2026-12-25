// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Features;

/// <summary>
/// The features tables' names in one dialect's convention and their configured column lengths, shared by the
/// relational repositories and each provider's schema contribution so the DDL and the statements name the same
/// objects and size the same columns.
/// </summary>
internal sealed class RelationalFeaturesTables
{
    public RelationalFeaturesTables(ISqlDialect dialect, FeaturesStorageOptions options)
    {
        Dialect = dialect;
        Options = options;
        Schema = options.Schema;
        // A configured name is used verbatim; the default follows the dialect's convention.
        ValuesName = options.FeatureValuesTableName ?? dialect.Name("FeatureValues");
        DefinitionsName = options.FeatureDefinitionsTableName ?? dialect.Name("FeatureDefinitions");
        GroupsName = options.FeatureGroupDefinitionsTableName ?? dialect.Name("FeatureGroupDefinitions");
        ScopesName = options.FeatureValueScopesTableName ?? dialect.Name("FeatureValueScopes");
        Values = dialect.Qualify(Schema, ValuesName);
        Definitions = dialect.Qualify(Schema, DefinitionsName);
        Groups = dialect.Qualify(Schema, GroupsName);
        Scopes = dialect.Qualify(Schema, ScopesName);
    }

    public ISqlDialect Dialect { get; }

    /// <summary>The storage options the names came from; the source of every column length.</summary>
    public FeaturesStorageOptions Options { get; }

    public string Schema { get; }

    /// <summary>The unqualified, unquoted value table name.</summary>
    public string ValuesName { get; }

    /// <summary>The unqualified, unquoted feature definition table name.</summary>
    public string DefinitionsName { get; }

    /// <summary>The unqualified, unquoted group definition table name.</summary>
    public string GroupsName { get; }

    /// <summary>The unqualified, unquoted scope lock table name.</summary>
    public string ScopesName { get; }

    /// <summary>The quoted, schema-qualified value table.</summary>
    public string Values { get; }

    /// <summary>The quoted, schema-qualified feature definition table.</summary>
    public string Definitions { get; }

    /// <summary>The quoted, schema-qualified group definition table.</summary>
    public string Groups { get; }

    /// <summary>The quoted, schema-qualified scope lock table.</summary>
    public string Scopes { get; }

    /// <summary>Returns a column, in the dialect's convention and quoted.</summary>
    public string Column(string pascalName) => Dialect.Quote(Dialect.Name(pascalName));
}
