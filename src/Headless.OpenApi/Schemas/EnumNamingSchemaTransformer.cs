// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Headless.Serializer.Converters;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>A custom converter is opaque to the schema exporter, including as the element of an array or a dictionary.</summary>
internal sealed class EnumNamingSchemaTransformer : IOpenApiSchemaTransformer
{
    public async Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var info = context.JsonTypeInfo;
        if (context.JsonPropertyInfo?.CustomConverter is not null)
        {
            return;
        }

        var item = info.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary ? info.ElementType : null;
        var type = item ?? info.Type;
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (
            !underlying.IsEnum
            || info.Options.GetTypeInfo(underlying).Converter is not INamedEnumJsonConverter converter
        )
        {
            return;
        }

        if (item is not null)
        {
            // The exporter leaves the element out; the generator's own schema for it refers to the enum's component.
            if (info.Kind == JsonTypeInfoKind.Dictionary)
            {
                schema.AdditionalProperties ??= await context.GetOrCreateSchemaAsync(
                    item,
                    cancellationToken: cancellationToken
                );
            }
            else
            {
                schema.Items ??= await context.GetOrCreateSchemaAsync(item, cancellationToken: cancellationToken);
            }

            return;
        }

        var nullable = type != underlying;

        // The shapes the exporter gives the platform's converter: a list of names has no type, and flags have no list.
        if (underlying.IsDefined(typeof(FlagsAttribute), inherit: false))
        {
            // Nullable and required uses share the component, and the generator marks the nullable ones where they are.
            schema.Type = JsonSchemaType.String;

            return;
        }

        schema.Enum = [.. converter.Names.CanonicalNames.Select(name => (JsonNode)JsonValue.Create(name))];

        if (nullable)
        {
            schema.Enum.Add(null!);
        }
    }
}
