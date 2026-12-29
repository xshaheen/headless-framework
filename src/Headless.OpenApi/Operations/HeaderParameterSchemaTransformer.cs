// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Serializer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>Types every header parameter as <c>type: string</c>, because a header travels as text.</summary>
/// <remarks>
/// The native generator types a bound header by its CLR type, so an <see langword="int"/> header becomes an integer, or an
/// integer-or-string union under the Headless JSON options. A generated client would then ask for a number and have to
/// format it itself. A string schema keeps its format; any other schema, a component reference included, is replaced.
/// Under the host's <see cref="EnumNaming"/> the replacement also lists an enum's names, because the header then binds
/// exactly those.
/// </remarks>
internal sealed class HeaderParameterSchemaTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var hasNaming = context.ApplicationServices.GetService<EnumNaming>() is not null;

        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            if (parameter.In != ParameterLocation.Header)
            {
                continue;
            }

            if (
                parameter.Schema is OpenApiSchema { Type: { } type } existing
                && (type & ~JsonSchemaType.Null) == JsonSchemaType.String
            )
            {
                existing.Type = JsonSchemaType.String;
                continue;
            }

            parameter.Schema = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = hasNaming ? _EnumNames(parameter.Schema) : null,
            };
        }

        return Task.CompletedTask;
    }

    private static List<JsonNode>? _EnumNames(IOpenApiSchema? schema)
    {
        var names = schema?.Enum?.Where(x => x?.GetValueKind() == JsonValueKind.String).ToList();

        return names is { Count: > 0 } ? names : null;
    }
}
