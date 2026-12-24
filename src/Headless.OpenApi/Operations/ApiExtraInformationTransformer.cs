// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Copies API Explorer facts the native generator leaves out: deprecation, and model-metadata parameter
/// descriptions.
/// </summary>
/// <remarks>
/// An operation is deprecated when its endpoint carries <see cref="ObsoleteAttribute"/>. A parameter without a
/// description takes the model-metadata description (<c>[Display(Description = ...)]</c>). The native generator already
/// marks a parameter required from the same API Explorer flag, so this transformer leaves the parameter's required flag
/// alone.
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

        operation.Deprecated |= description.GetEndpointMetadata().OfType<ObsoleteAttribute>().Any();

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
