// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Model-building helpers for <see cref="LocalizedText"/> columns: provider-aware JSON column types,
/// <see cref="LocalizedTextFunctions.Value"/> SQL translation, and save-synced cross-language search columns.
/// </summary>
[PublicAPI]
public static class HeadlessLocalizedTextModelBuilderExtensions
{
    internal const string PostgreSqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    internal const string SqlServerProviderName = "Microsoft.EntityFrameworkCore.SqlServer";
    internal const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>
    /// Configures <see cref="LocalizedText"/> provider mappings on <paramref name="modelBuilder"/>: registers
    /// <see cref="LocalizedTextFunctions.Value"/> SQL translation for PostgreSQL, SQL Server, or SQLite, and sets
    /// the <c>jsonb</c> column type on PostgreSQL for any <see cref="LocalizedText"/> property that does not declare
    /// an explicit column type.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="providerName">
    /// The EF Core provider name (<c>Database.ProviderName</c>), such as <c>"Npgsql.EntityFrameworkCore.PostgreSQL"</c>,
    /// <c>"Microsoft.EntityFrameworkCore.SqlServer"</c>, or <c>"Microsoft.EntityFrameworkCore.Sqlite"</c>.
    /// </param>
    /// <returns>The model builder, for chaining.</returns>
    /// <remarks>
    /// <c>HeadlessDbContext</c> registers this automatically via its model convention. On a plain
    /// <see cref="DbContext"/>, prefer calling
    /// <see cref="HeadlessModelConfigurationBuilderExtensions.AddHeadlessLocalizedText"/> inside
    /// <c>ConfigureConventions</c> so model finalization covers every entity regardless of order; when calling
    /// <see cref="HasHeadlessLocalizedText"/> inside <c>OnModelCreating</c>, invoke it after all entity, owned-type,
    /// and complex-type configurations.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <see langword="null"/>.</exception>
    public static ModelBuilder HasHeadlessLocalizedText(this ModelBuilder modelBuilder, string? providerName)
    {
        Argument.IsNotNull(modelBuilder);

        if (string.Equals(providerName, PostgreSqlProviderName, StringComparison.Ordinal))
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                .HasTranslation(LocalizedTextFunctions.TranslatePostgreSql);
            function.IsNullable(true);
            function.HasParameter("text").Metadata.TypeMapping = LocalizedTextFunctions.CreateParameterTypeMapping(
                "jsonb"
            );

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                _ApplyPostgreSqlJsonbColumnType(entityType);
            }
        }
        else if (string.Equals(providerName, SqlServerProviderName, StringComparison.Ordinal))
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                .HasTranslation(LocalizedTextFunctions.TranslateSqlServer);
            function.IsNullable(true);
            function.HasParameter("text").Metadata.TypeMapping = LocalizedTextFunctions.CreateParameterTypeMapping(
                "nvarchar(max)"
            );
        }
        else if (string.Equals(providerName, SqliteProviderName, StringComparison.Ordinal))
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                .HasTranslation(LocalizedTextFunctions.TranslateSqlite);
            function.IsNullable(true);
            function.HasParameter("text").Metadata.TypeMapping = LocalizedTextFunctions.CreateParameterTypeMapping(
                "TEXT"
            );
        }

        return modelBuilder;
    }

    private static void _ApplyPostgreSqlJsonbColumnType(IMutableTypeBase type)
    {
        foreach (var property in type.GetDeclaredProperties())
        {
            if (property.ClrType == typeof(LocalizedText) && property.GetColumnType() is null)
            {
                property.SetColumnType("jsonb");
            }
        }

        foreach (var complexProperty in type.GetDeclaredComplexProperties())
        {
            _ApplyPostgreSqlJsonbColumnType(complexProperty.ComplexType);
        }
    }

    /// <summary>
    /// Declares <paramref name="search"/> as the flattened cross-language search column of <paramref name="source"/>.
    /// On every save, <c>HeadlessDbContext</c> (or <see cref="LocalizedSearchSaveChangesInterceptor"/> on a
    /// plain <see cref="DbContext"/>) populates <paramref name="search"/> with
    /// <see cref="LocalizedText.ToSearchText"/> whenever the entity is added or <paramref name="source"/> changes.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="source">The <see cref="LocalizedText"/> property to flatten.</param>
    /// <param name="search">The mapped <see cref="string"/> column that stores the flattened search text.</param>
    /// <returns>The entity type builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static EntityTypeBuilder<TEntity> HasLocalizedSearchColumn<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        Expression<Func<TEntity, string?>> search
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNull(search);

        var sourceName = builder.Property(source).Metadata.Name;
        var searchName = builder.Property(search).Metadata.Name;

        _AddSearchColumnMapping(builder.Metadata, sourceName, searchName);

        return builder;
    }

    /// <summary>
    /// Declares a shadow <see cref="string"/> property named <paramref name="searchPropertyName"/> as the flattened
    /// cross-language search column of <paramref name="source"/>. Query it with
    /// <c>EF.Property&lt;string?&gt;(entity, name)</c>.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="source">The <see cref="LocalizedText"/> property to flatten.</param>
    /// <param name="searchPropertyName">The shadow property name.</param>
    /// <returns>The entity type builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="searchPropertyName"/> is blank.</exception>
    public static EntityTypeBuilder<TEntity> HasLocalizedSearchColumn<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, LocalizedText?>> source,
        string searchPropertyName
    )
        where TEntity : class
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(source);
        Argument.IsNotNullOrWhiteSpace(searchPropertyName);

        var sourceName = builder.Property(source).Metadata.Name;
        var searchName = builder.Property<string?>(searchPropertyName).Metadata.Name;

        _AddSearchColumnMapping(builder.Metadata, sourceName, searchName);

        return builder;
    }

    private static void _AddSearchColumnMapping(IMutableEntityType entityType, string sourceName, string searchName)
    {
        var mappings =
            entityType.FindAnnotation(HeadlessLocalizedSearchSync.AnnotationName)?.Value
            as List<HeadlessLocalizedSearchSync.Mapping>;

        if (mappings is null)
        {
            mappings = [];
            entityType.SetAnnotation(HeadlessLocalizedSearchSync.AnnotationName, mappings);
        }

        for (var i = 0; i < mappings.Count; i++)
        {
            if (string.Equals(mappings[i].SearchPropertyName, searchName, StringComparison.Ordinal))
            {
                mappings[i] = new HeadlessLocalizedSearchSync.Mapping(sourceName, searchName);

                return;
            }
        }

        mappings.Add(new HeadlessLocalizedSearchSync.Mapping(sourceName, searchName));
    }
}
