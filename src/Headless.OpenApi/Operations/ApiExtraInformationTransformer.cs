// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Copies the API Explorer fact the native generator leaves out: model-metadata parameter descriptions.
/// </summary>
/// <remarks>
/// A parameter without a description takes the model-metadata description (<c>[Display(Description = ...)]</c>). The
/// native generator already marks a parameter required and an <see cref="ObsoleteAttribute"/> endpoint deprecated, so
/// this transformer leaves both alone.
/// </remarks>
internal sealed class ApiExtraInformationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var description = context.Description;

        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            var parameterDescription = description.ParameterDescriptions.FirstOrDefault(x =>
                string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
            );

            if (parameterDescription is null)
            {
                continue;
            }

            parameter.Description ??= parameterDescription.ModelMetadata?.Description;
        }

        return Task.CompletedTask;
    }
}
