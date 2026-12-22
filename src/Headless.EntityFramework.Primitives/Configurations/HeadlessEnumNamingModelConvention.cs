// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>
/// Applies the host's <see cref="EnumNaming"/> to the finished model: enum columns when it says so, and the JSON the
/// framework's converters write.
/// </summary>
/// <remarks>
/// It runs over the finished model so a column with its own conversion keeps it. An enum the framework declares is
/// stored by member name, because the framework's queries, filters, and indexes name its values, and an entity the
/// framework declares keeps its JSON for the same reason.
/// </remarks>
internal sealed class HeadlessEnumNamingModelConvention(EnumNaming naming) : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context
    )
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            _Process(entityType);
        }
    }

    private void _Process(IConventionTypeBase type)
    {
        foreach (var property in type.GetDeclaredProperties())
        {
            if (naming.Storage == EnumStorageNaming.SamePolicy)
            {
                _NameColumn(property);
            }

            if (
                !EnumNaming.IsFrameworkType(type.ClrType)
                && property.GetValueConverter() is IStorageJsonValueConverter json
                && json.WithEnumNaming(naming) is { } converter
            )
            {
                // The framework's own mappings are explicit configuration, which a convention may not replace through
                // the builder.
                var mutable = (IMutableProperty)property;
                mutable.SetValueConverter(converter);

                // The comparer asks whether the stored JSON would change, so it has to write the same JSON.
                if (
                    property.GetValueComparer() is IStorageJsonValueComparer jsonComparer
                    && jsonComparer.WithEnumNaming(naming) is { } comparer
                )
                {
                    mutable.SetValueComparer(comparer);
                }
            }
        }

        foreach (var complexProperty in type.GetDeclaredComplexProperties())
        {
            _Process(complexProperty.ComplexType);
        }
    }

    private void _NameColumn(IConventionProperty property)
    {
        var enumType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;

        if (enumType.IsEnum)
        {
            if (property.GetValueConverter() is not null || property.GetProviderClrType() is not null)
            {
                return;
            }

            // EF Core gave an enum inside a JSON column a number writer, which wins over a conversion, because it had
            // none when that convention ran.
            if (property.GetJsonValueReaderWriterTypeConfigurationSource() == ConfigurationSource.Convention)
            {
                property.SetJsonValueReaderWriterType(readerWriterType: null);
            }

            if (EnumNaming.IsFrameworkType(enumType))
            {
                property.Builder.HasConversion(typeof(string));
            }
            else
            {
                property.Builder.HasConversion(_CreateConverter(enumType));
            }

            return;
        }

        if (
            property.GetElementType() is { } element
            && (Nullable.GetUnderlyingType(element.ClrType) ?? element.ClrType) is { IsEnum: true } elementType
            && !EnumNaming.IsFrameworkType(elementType)
            && element.GetValueConverter() is null
            && element.GetProviderClrType() is null
        )
        {
            element.Builder.HasConversion(_CreateConverter(elementType));
        }
    }

    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "EF Core builds a model at run time only where dynamic code is supported."
    )]
    private ValueConverter _CreateConverter(Type enumType)
    {
        return (ValueConverter)
            Activator.CreateInstance(typeof(EnumNamingValueConverter<>).MakeGenericType(enumType), naming)!;
    }
}
