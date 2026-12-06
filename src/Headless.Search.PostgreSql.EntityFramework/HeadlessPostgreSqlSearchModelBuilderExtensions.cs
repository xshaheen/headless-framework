// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Configures PostgreSQL <c>pg_trgm</c> trigram indexes in an EF Core model.</summary>
[PublicAPI]
public static class HeadlessPostgreSqlSearchModelBuilderExtensions
{
    /// <summary>
    /// Declares a GIN <c>gin_trgm_ops</c> trigram index on <paramref name="property" /> and ensures the model declares
    /// the <c>pg_trgm</c> PostgreSQL extension.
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

        builder.Metadata.Model.GetOrAddPostgresExtension(schema: null, name: "pg_trgm", version: null);

        return builder.HasIndex(propertyName).HasMethod("gin").HasOperators("gin_trgm_ops");
    }

    /// <summary>
    /// Declares a GIN <c>gin_trgm_ops</c> trigram index on the property named <paramref name="propertyName" /> (mapped
    /// or shadow) and ensures the model declares the <c>pg_trgm</c> PostgreSQL extension.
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

        builder.Metadata.Model.GetOrAddPostgresExtension(schema: null, name: "pg_trgm", version: null);

        return builder.HasIndex(propertyName).HasMethod("gin").HasOperators("gin_trgm_ops");
    }
}
