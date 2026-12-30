// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Restores the component, nullability, and attribute metadata that <c>System.Text.Json</c>'s schema exporter drops
/// when a constructor parameter with a default value maps to a custom-converter type.
/// </summary>
/// <remarks>
/// For a custom converter whose schema is opaque, <c>JsonSchemaExporter</c> creates a boolean <see langword="true"/>
/// schema with its <c>ExporterContext</c> attached. When the property has an associated constructor parameter with a
/// default value, <c>JsonSchema.EnsureMutable</c> replaces that <see langword="true"/> schema with a fresh empty
/// <c>JsonSchema</c> without copying <c>ExporterContext</c>, so <c>Microsoft.AspNetCore.OpenApi</c>'s
/// <c>TransformSchemaNode</c> callback never runs for that property. Without this transformer, the property loses its
/// <c>x-schema-id</c>, <c>x-is-nullable-property</c>, and description metadata, staying inline instead of referencing
/// its component schema.
/// </remarks>
internal sealed class DefaultValueSchemaMetadataTransformer(OpenApiOptions options) : IOpenApiSchemaTransformer
{
    private const string _RefDescriptionKey = "x-ref-description";
    private const string _RefDefaultKey = "x-ref-default";

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (
            context.JsonPropertyInfo is not { AssociatedParameter.HasDefaultValue: true } propertyInfo
            || _HasSchemaId(schema)
        )
        {
            return Task.CompletedTask;
        }

        var schemaId = options.CreateSchemaReferenceId(context.JsonTypeInfo);
        if (string.IsNullOrEmpty(schemaId))
        {
            return Task.CompletedTask;
        }

        var metadata = schema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
        metadata[OpenApiSchemaNullability.SchemaIdKey] = schemaId;

        if (_ShouldApplyNullablePropertySchema(propertyInfo))
        {
            metadata[OpenApiSchemaNullability.NullablePropertyKey] = true;
        }

        _ApplyTypeDescription(schema, context.JsonTypeInfo.Type);
        _ApplyPropertyAttributes(metadata, propertyInfo, context.JsonTypeInfo);

        return Task.CompletedTask;
    }

    private static bool _HasSchemaId(OpenApiSchema schema)
    {
        return schema.Metadata?.TryGetValue(OpenApiSchemaNullability.SchemaIdKey, out var value) == true
            && value is string { Length: > 0 };
    }

    private static bool _ShouldApplyNullablePropertySchema(JsonPropertyInfo jsonPropertyInfo)
    {
        if (jsonPropertyInfo.AttributeProvider is not PropertyInfo propertyInfo)
        {
            return false;
        }

        var nullability = new NullabilityInfoContext().Create(propertyInfo);
        return nullability.ReadState == NullabilityState.Nullable
            || (jsonPropertyInfo.Set is not null && nullability.WriteState == NullabilityState.Nullable);
    }

    private static void _ApplyTypeDescription(OpenApiSchema schema, Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (
            string.IsNullOrEmpty(schema.Description)
            && underlying.GetCustomAttributes(inherit: false).OfType<DescriptionAttribute>().LastOrDefault()
                is { } description
        )
        {
            schema.Description = description.Description;
        }
    }

    private static void _ApplyPropertyAttributes(
        IDictionary<string, object> metadata,
        JsonPropertyInfo propertyInfo,
        JsonTypeInfo typeInfo
    )
    {
        if (propertyInfo.AttributeProvider is not { } attributeProvider)
        {
            return;
        }

        var attributes = attributeProvider.GetCustomAttributes(inherit: false);

        if (attributes.OfType<DescriptionAttribute>().LastOrDefault() is { } description)
        {
            metadata.TryAdd(_RefDescriptionKey, description.Description);
        }

        if (
            attributes.OfType<DefaultValueAttribute>().LastOrDefault() is { Value: { } defaultValue }
            && JsonSerializer.SerializeToNode(defaultValue, typeInfo) is { } defaultNode
        )
        {
            metadata.TryAdd(_RefDefaultKey, defaultNode);
        }
    }
}
