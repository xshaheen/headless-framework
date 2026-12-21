// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization.Metadata;
using Headless.Primitives;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Describes <see cref="LocalizedText"/> as a JSON object mapping BCP-47 culture keys to strings
/// (<c>type: object</c>, <c>additionalProperties: { type: string }</c>), matching
/// <see cref="LocalizedTextJsonConverter"/>.
/// </summary>
/// <remarks>
/// <see cref="LocalizedText"/> serializes through its own converter without implementing <c>IPrimitive&lt;T&gt;</c>,
/// so the native generator otherwise emits an empty schema (<c>{}</c>) and omits <c>items</c> and
/// <c>additionalProperties</c> on collections and dictionaries of <see cref="LocalizedText"/>. Unlike
/// <see cref="PrimitiveSchemaTransformer"/>, <see cref="LocalizedText"/> keeps its component schema so generated
/// clients can reuse a single named type and nullable properties keep the standard <c>oneOf: [$ref, null]</c> shape.
/// </remarks>
internal sealed class LocalizedTextSchemaTransformer : IOpenApiSchemaTransformer
{
    public async Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (context.JsonTypeInfo.Type == typeof(LocalizedText))
        {
            _DescribeLocalizedText(schema, context);

            return;
        }

        if (context.JsonTypeInfo.ElementType != typeof(LocalizedText))
        {
            return;
        }

        if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Enumerable && schema.Items is null)
        {
            schema.Items = await context.GetOrCreateSchemaAsync(
                typeof(LocalizedText),
                parameterDescription: null,
                cancellationToken
            );
        }
        else if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Dictionary && schema.AdditionalProperties is null)
        {
            schema.AdditionalProperties = await context.GetOrCreateSchemaAsync(
                typeof(LocalizedText),
                parameterDescription: null,
                cancellationToken
            );
            schema.AdditionalPropertiesAllowed = true;
        }
    }

    private static void _DescribeLocalizedText(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        var isComponent =
            schema.Metadata?.TryGetValue(OpenApiSchemaNullability.SchemaIdKey, out var id) == true
            && id is string { Length: > 0 };
        var inlineNullable =
            !isComponent
            && (context.JsonPropertyInfo is { IsGetNullable: true } || OpenApiSchemaNullability.IsNullable(schema));

        schema.Type = inlineNullable ? JsonSchemaType.Object | JsonSchemaType.Null : JsonSchemaType.Object;
        schema.Format = null;
        schema.Properties = null;
        schema.Required = null;
        schema.Items = null;
        schema.OneOf = null;
        schema.AnyOf = null;
        schema.AllOf = null;
        schema.Pattern = null;
        schema.AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.String };
        schema.AdditionalPropertiesAllowed = true;
    }
}
