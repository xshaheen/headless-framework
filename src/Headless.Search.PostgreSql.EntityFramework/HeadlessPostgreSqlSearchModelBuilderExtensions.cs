// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Headless;
using Headless.Checks;
using Headless.Hosting;
using Headless.Primitives;
using Headless.Search.PostgreSql;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Configures PostgreSQL <c>pg_trgm</c> trigram indexes and normalized search keys in an EF Core model.</summary>
public static class HeadlessPostgreSqlSearchModelBuilderExtensions
{
    /// <summary>
    /// Declares <paramref name="key" /> as a stored generated search key computed by <paramref name="functionName" />
    /// over <paramref name="source" />, with a GIN <c>gin_trgm_ops</c> index and <c>pg_trgm</c> extension declaration.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="source">The text property the key is built from; it keeps the original text for display.</param>
    /// <param name="key">The key property. The database writes it; the application only reads it.</param>
    /// <param name="functionName">
    /// The immutable PostgreSQL normalization function name (for example <c>"latin_norm_v1"</c>).
    /// </param>
    /// <param name="functionSchema">
    /// Optional schema holding <paramref name="functionName" /> (for example <c>"headless"</c>); <see langword="null" />
    /// for an unqualified function call.
    /// </param>
    /// <param name="sourceColumn">
    /// The source's column name, when it is configured after this call or renamed by a convention that runs later.
    /// The default is the source's column name at the time of this call.
    /// </param>
    /// <returns>The entity type builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="functionName" /> is blank, or <paramref name="functionSchema" /> is provided and blank.
    /// </exception>
    public static EntityTypeBuilder<TEntity> HasNormalizedSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, string?>> source,
        Expression<Func<TEntity, string?>> key,
        string functionName,
        string? functionSchema = null,
        string? sourceColumn = null
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNull(key);

        return _HasNormalizedSearchKey(
            builder,
            source,
            builder.Property(key),
            functionName,
            functionSchema,
            sourceColumn
        );
    }

    /// <summary>
    /// Declares a shadow <see cref="string" /> property named <paramref name="keyProperty" /> as a stored generated
    /// search key computed by <paramref name="functionName" /> over <paramref name="source" />, with a GIN
    /// <c>gin_trgm_ops</c> index.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="source">The text property the key is built from.</param>
    /// <param name="keyProperty">The shadow key property; query it with <c>EF.Property&lt;string&gt;(entity, name)</c>.</param>
    /// <param name="functionName">The immutable PostgreSQL normalization function name.</param>
    /// <param name="functionSchema">Optional schema holding <paramref name="functionName" />.</param>
    /// <param name="sourceColumn">The source's column name, when it differs from its name at the time of this call.</param>
    /// <returns>The entity type builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="keyProperty" /> or <paramref name="functionName" /> is blank, or
    /// <paramref name="functionSchema" /> is provided and blank.
    /// </exception>
    public static EntityTypeBuilder<TEntity> HasNormalizedSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, string?>> source,
        string keyProperty,
        string functionName,
        string? functionSchema = null,
        string? sourceColumn = null
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNullOrWhiteSpace(keyProperty);

        return _HasNormalizedSearchKey(
            builder,
            source,
            builder.Property<string?>(keyProperty),
            functionName,
            functionSchema,
            sourceColumn
        );
    }

    /// <summary>
    /// Declares <paramref name="key" /> as a stored generated cross-language search key computed by
    /// <c>localized_text_v1</c> over a <see cref="LocalizedText" /> <c>jsonb</c> property, with a GIN
    /// <c>gin_trgm_ops</c> trigram index.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasLocalizedTextSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        Expression<Func<TEntity, string?>> key,
        string functionSchema = HeadlessStorageDefaults.Schema,
        string? sourceColumn = null
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNull(key);

        return _HasLocalizedTextSearchKey(builder, source, builder.Property(key), functionSchema, sourceColumn);
    }

    /// <summary>
    /// Declares a shadow <see cref="string" /> property named <paramref name="keyProperty" /> as a stored generated
    /// cross-language search key computed by <c>localized_text_v1</c> over a <see cref="LocalizedText" /> <c>jsonb</c>
    /// property, with a GIN <c>gin_trgm_ops</c> trigram index.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasLocalizedTextSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        string keyProperty,
        string functionSchema = HeadlessStorageDefaults.Schema,
        string? sourceColumn = null
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNullOrWhiteSpace(keyProperty);

        return _HasLocalizedTextSearchKey(
            builder,
            source,
            builder.Property<string?>(keyProperty),
            functionSchema,
            sourceColumn
        );
    }

    /// <summary>
    /// Declares <paramref name="key" /> as a stored generated search key computed by <paramref name="functionName" />
    /// over <c>localized_text_v1</c> of a <see cref="LocalizedText" /> <c>jsonb</c> property, with a GIN
    /// <c>gin_trgm_ops</c> index.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasNormalizedSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        Expression<Func<TEntity, string?>> key,
        string functionName,
        string? functionSchema = null,
        string? sourceColumn = null,
        string localizedFunctionSchema = HeadlessStorageDefaults.Schema
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNull(key);

        return _HasLocalizedNormalizedSearchKey(
            builder,
            source,
            builder.Property(key),
            functionName,
            functionSchema,
            sourceColumn,
            localizedFunctionSchema
        );
    }

    /// <summary>
    /// Declares a shadow <see cref="string" /> property named <paramref name="keyProperty" /> as a stored generated
    /// search key computed by <paramref name="functionName" /> over <c>localized_text_v1</c> of a
    /// <see cref="LocalizedText" /> <c>jsonb</c> property, with a GIN <c>gin_trgm_ops</c> index.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasNormalizedSearchKey<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        string keyProperty,
        string functionName,
        string? functionSchema = null,
        string? sourceColumn = null,
        string localizedFunctionSchema = HeadlessStorageDefaults.Schema
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNullOrWhiteSpace(keyProperty);

        return _HasLocalizedNormalizedSearchKey(
            builder,
            source,
            builder.Property<string?>(keyProperty),
            functionName,
            functionSchema,
            sourceColumn,
            localizedFunctionSchema
        );
    }

    private static EntityTypeBuilder<TEntity> _HasLocalizedTextSearchKey<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        PropertyBuilder<string?> key,
        string functionSchema,
        string? sourceColumn
    )
        where TEntity : class
    {
        Argument.IsNotNullOrWhiteSpace(functionSchema);

        if (sourceColumn is not null)
        {
            Argument.IsNotNullOrWhiteSpace(sourceColumn);
        }

        var column = sourceColumn ?? builder.Property(source).Metadata.GetColumnName();
        key.HasComputedColumnSql(PostgreSqlLocalizedTextSearchFunction.Call(functionSchema, column), stored: true);
        builder.HasTrigramIndex(key.Metadata.Name);

        return builder;
    }

    private static EntityTypeBuilder<TEntity> _HasLocalizedNormalizedSearchKey<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        PropertyBuilder<string?> key,
        string functionName,
        string? functionSchema,
        string? sourceColumn,
        string localizedFunctionSchema
    )
        where TEntity : class
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsNotNullOrWhiteSpace(localizedFunctionSchema);

        if (functionSchema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(functionSchema);
        }

        if (sourceColumn is not null)
        {
            Argument.IsNotNullOrWhiteSpace(sourceColumn);
        }

        var column = sourceColumn ?? builder.Property(source).Metadata.GetColumnName();
        var flattenCall = PostgreSqlLocalizedTextSearchFunction.Call(localizedFunctionSchema, column);
        var expression = $"{PostgreSqlSearchFunction.QualifiedName(functionSchema, functionName)}({flattenCall})";
        key.HasComputedColumnSql(expression, stored: true);
        builder.HasTrigramIndex(key.Metadata.Name);

        return builder;
    }

    private static EntityTypeBuilder<TEntity> _HasNormalizedSearchKey<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, string?>> source,
        PropertyBuilder<string?> key,
        string functionName,
        string? functionSchema,
        string? sourceColumn
    )
        where TEntity : class
    {
        Argument.IsNotNullOrWhiteSpace(functionName);

        if (functionSchema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(functionSchema);
        }

        if (sourceColumn is not null)
        {
            Argument.IsNotNullOrWhiteSpace(sourceColumn);
        }

        var column = sourceColumn ?? builder.Property(source).Metadata.GetColumnName();
        key.HasComputedColumnSql(PostgreSqlSearchFunction.Call(functionSchema, functionName, column), stored: true);
        builder.HasTrigramIndex(key.Metadata.Name);

        return builder;
    }

    /// <summary>
    /// Declares a named GIN <c>gin_trgm_ops</c> trigram index on <paramref name="property" /> and ensures the model
    /// declares the <c>pg_trgm</c> PostgreSQL extension.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="property">The text column to index for trigram <c>LIKE</c>, <c>ILIKE</c>, and word-similarity queries.</param>
    /// <returns>The index builder, for chaining (for example <c>.HasDatabaseName(...)</c> or <c>.HasFilter(...)</c>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder" /> or <paramref name="property" /> is <see langword="null" />.</exception>
    public static IndexBuilder<TEntity> HasTrigramIndex<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, string?>> property
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(property);

        var propertyName = builder.Property(property).Metadata.Name;

        return _HasTrigramIndex(builder, propertyName);
    }

    /// <summary>
    /// Declares a named GIN <c>gin_trgm_ops</c> trigram index on the property named <paramref name="propertyName" />
    /// (mapped or shadow) and ensures the model declares the <c>pg_trgm</c> PostgreSQL extension.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="propertyName">The name of the text property to index.</param>
    /// <returns>The index builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="propertyName" /> is <see langword="null" /> or whitespace.</exception>
    public static IndexBuilder<TEntity> HasTrigramIndex<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        string propertyName
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(propertyName);

        return _HasTrigramIndex(builder, propertyName);
    }

    private static IndexBuilder<TEntity> _HasTrigramIndex<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        string propertyName
    )
        where TEntity : class
    {
        builder.Metadata.Model.GetOrAddPostgresExtension(schema: null, name: "pg_trgm", version: null);

        // Use a distinct named index so the GIN trigram index never collides with an unnamed B-tree or unique index
        // on the same property.
        var indexName = _TrigramIndexName(
            builder.Metadata.GetTableName() ?? builder.Metadata.ShortName(),
            propertyName
        );

        return builder.HasIndex([propertyName], indexName).HasMethod("gin").HasOperators("gin_trgm_ops");
    }

    private static string _TrigramIndexName(string tableOrEntity, string propertyName)
    {
        var candidate = $"IX_{tableOrEntity}_{propertyName}_trgm";

        if (Encoding.UTF8.GetByteCount(candidate) <= StorageIdentifier.PostgreSql.IdentifierMaxLength)
        {
            return candidate;
        }

        // Preserve a deterministic, collision-resistant name within PostgreSQL's 63-byte NAMEDATALEN limit.
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)))[..8];
        const string suffix = "_trgm";
        var maxPrefixBytes = StorageIdentifier.PostgreSql.IdentifierMaxLength - hash.Length - 1 - suffix.Length;
        var prefix = candidate;

        while (Encoding.UTF8.GetByteCount(prefix) > maxPrefixBytes)
        {
            prefix =
                prefix.Length >= 2 && char.IsLowSurrogate(prefix[^1]) && char.IsHighSurrogate(prefix[^2])
                    ? prefix[..^2]
                    : prefix[..^1];
        }

        if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1]))
        {
            prefix = prefix[..^1];
        }

        return $"{prefix}_{hash}{suffix}";
    }
}
