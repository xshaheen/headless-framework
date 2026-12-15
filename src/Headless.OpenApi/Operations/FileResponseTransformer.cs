// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>Describes the file sent on the wire instead of the properties of the ASP.NET Core result.</summary>
internal sealed class FileResponseTransformer : IOpenApiSchemaTransformer, IOpenApiOperationTransformer
{
    private const string _FileResultKey = "Headless:FileResult";

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var type = context.JsonTypeInfo.Type;
        if (
            context.ParameterDescription is null
            && context.JsonPropertyInfo is null
            && schema.Type == JsonSchemaType.Object
            && (type.IsAssignableTo(typeof(IFileHttpResult)) || type.IsAssignableTo(typeof(FileResult)))
        )
        {
            // One result can serve both text and binary files. Keep its schema inline and mark only the
            // generated object so an operation transformer that supplies its own schema keeps it.
            schema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
            schema.Metadata.Remove(OpenApiSchemaNullability.SchemaIdKey);
            schema.Metadata[_FileResultKey] = true;
        }

        return Task.CompletedTask;
    }

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        foreach (var (status, response) in operation.Responses ?? [])
        {
            if (
                !status.StartsWith('2')
                || status is "204" or "205"
                || response is not OpenApiResponse { Content: { } content }
            )
            {
                continue;
            }

            foreach (var (mediaType, media) in content)
            {
                if (
                    media.Schema is OpenApiSchema { Type: JsonSchemaType.Object } schema
                    && schema.Metadata?.ContainsKey(_FileResultKey) == true
                )
                {
                    media.Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Format = mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? null : "binary",
                    };
                }
            }
        }

        return Task.CompletedTask;
    }
}
