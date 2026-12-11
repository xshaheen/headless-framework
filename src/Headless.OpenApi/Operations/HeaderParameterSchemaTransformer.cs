// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>Types every header parameter as <c>type: string</c>, because a header travels as text.</summary>
/// <remarks>
/// The native generator types a bound header by its CLR type, so an <see langword="int"/> header becomes an integer, or an
/// integer-or-string union under the Headless JSON options. A generated client would then ask for a number and have to
/// format it itself. A string schema keeps its format; any other schema, a component reference included, is replaced.
/// </remarks>
internal sealed class HeaderParameterSchemaTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            if (
                parameter.In != ParameterLocation.Header
                || parameter.Schema is OpenApiSchema { Type: JsonSchemaType.String }
            )
            {
                continue;
            }

            parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String };
        }

        return Task.CompletedTask;
    }
}
