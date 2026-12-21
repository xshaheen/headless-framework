// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Headless.EntityFramework;

/// <summary>
/// Model convention that sets <c>jsonb</c> on PostgreSQL for <see cref="LocalizedText"/> properties without an
/// explicit column type and registers <see cref="LocalizedTextFunctions.Value"/> SQL translation for PostgreSQL,
/// SQL Server, and SQLite.
/// </summary>
[PublicAPI]
public sealed class HeadlessLocalizedTextModelConvention(string? providerName) : IModelFinalizingConvention
{
    /// <inheritdoc/>
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context
    )
    {
        if (
            string.Equals(
                providerName,
                HeadlessLocalizedTextModelBuilderExtensions.PostgreSqlProviderName,
                StringComparison.Ordinal
            )
        )
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                ?.HasTranslation(LocalizedTextFunctions.TranslatePostgreSql);
            function?.IsNullable(nullable: true);
            function?.HasParameter("text")?.HasTypeMapping(LocalizedTextFunctions.CreateParameterTypeMapping("jsonb"));

            foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
            {
                _ApplyPostgreSqlJsonbColumnType(entityType);
            }
        }
        else if (
            string.Equals(
                providerName,
                HeadlessLocalizedTextModelBuilderExtensions.SqlServerProviderName,
                StringComparison.Ordinal
            )
        )
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                ?.HasTranslation(LocalizedTextFunctions.TranslateSqlServer);
            function?.IsNullable(nullable: true);
            function
                ?.HasParameter("text")
                ?.HasTypeMapping(LocalizedTextFunctions.CreateParameterTypeMapping("nvarchar(max)"));
        }
        else if (
            string.Equals(
                providerName,
                HeadlessLocalizedTextModelBuilderExtensions.SqliteProviderName,
                StringComparison.Ordinal
            )
        )
        {
            var function = modelBuilder
                .HasDbFunction(LocalizedTextFunctions.ValueMethod)
                ?.HasTranslation(LocalizedTextFunctions.TranslateSqlite);
            function?.IsNullable(nullable: true);
            function?.HasParameter("text")?.HasTypeMapping(LocalizedTextFunctions.CreateParameterTypeMapping("TEXT"));
        }
    }

    private static void _ApplyPostgreSqlJsonbColumnType(IConventionTypeBase type)
    {
        foreach (var property in type.GetDeclaredProperties())
        {
            if (property.ClrType == typeof(LocalizedText))
            {
                property.Builder.HasColumnType("jsonb");
            }
        }

        foreach (var complexProperty in type.GetDeclaredComplexProperties())
        {
            _ApplyPostgreSqlJsonbColumnType(complexProperty.ComplexType);
        }
    }
}
