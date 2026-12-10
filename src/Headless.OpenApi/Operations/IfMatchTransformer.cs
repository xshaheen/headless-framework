// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Documents the required <c>If-Match</c> header, and its 400, 409, and 428 responses, on endpoints marked
/// <see cref="RequireIfMatchAttribute"/>. When the endpoint allows create-only writes
/// (<see cref="RequireIfMatchAttribute.AllowCreateOnly"/>), <c>If-Match</c> becomes optional, an optional
/// <c>If-None-Match</c> header documents the <c>*</c> alternative, and a 412 documents a create-only write on a
/// resource that already exists.
/// </summary>
internal sealed class IfMatchTransformer : IOpenApiOperationTransformer
{
    private const string _IfMatchHeaderName = "If-Match";
    private const string _IfNoneMatchHeaderName = "If-None-Match";

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (_GetRequirement(context.Description) is not { } requirement)
        {
            return Task.CompletedTask;
        }

        var createOnly = requirement.AllowCreateOnly;
        var parameters = operation.Parameters ??= [];

        // An action that binds the header itself ([FromHeader(Name = "If-Match")]) already declares it, and a
        // repeated name and location makes the document invalid; the filter still rejects a request without it.
        var declared = _FindHeader(parameters, _IfMatchHeaderName);

        if (declared is null)
        {
            parameters.Add(
                _CreateHeaderParameter(
                    _IfMatchHeaderName,
                    required: !createOnly,
                    createOnly
                        ? "One strong entity tag returned by the resource. Omit it and send If-None-Match: * to create the resource."
                        : "One strong entity tag returned by the resource."
                )
            );
        }
        else if (declared is OpenApiParameter concrete)
        {
            concrete.Required = !createOnly;
        }

        if (createOnly && _FindHeader(parameters, _IfNoneMatchHeaderName) is null)
        {
            parameters.Add(
                _CreateHeaderParameter(
                    _IfNoneMatchHeaderName,
                    required: false,
                    "Send * without If-Match to create the resource only when none exists."
                )
            );
        }

        var responses = operation.Responses ??= [];
        responses.TryAdd(
            OpenApiStatusCodes.BadRequest,
            new OpenApiResponse
            {
                Description = createOnly
                    ? "The supplied If-Match or If-None-Match value was invalid."
                    : "The supplied If-Match value was invalid.",
            }
        );
        // A tag that no longer matches the stored version fails the write as a concurrency conflict.
        responses.TryAdd(
            OpenApiStatusCodes.Conflict,
            new OpenApiResponse
            {
                Description = "The If-Match entity tag no longer matches the resource (g:concurrency_failure).",
            }
        );
        responses.TryAdd(
            OpenApiStatusCodes.PreconditionRequired,
            new OpenApiResponse
            {
                Description = createOnly
                    ? "Neither If-Match nor If-None-Match: * was supplied."
                    : "The required If-Match precondition was not supplied.",
            }
        );

        if (createOnly)
        {
            responses.TryAdd(
                OpenApiStatusCodes.PreconditionFailed,
                new OpenApiResponse
                {
                    Description = "If-None-Match: * was sent and the resource already exists (g:precondition_failed).",
                }
            );
        }

        return Task.CompletedTask;
    }

    // The runtime filters resolve the requirement through the same rule, so the document shows what they enforce.
    private static RequireIfMatchAttribute? _GetRequirement(ApiDescription description)
    {
        return IfMatchRequirement.Resolve(
            description.ActionDescriptor.EndpointMetadata,
            new EndpointMetadataCollection(description.GetEndpointMetadata())
        );
    }

    private static IOpenApiParameter? _FindHeader(IList<IOpenApiParameter> parameters, string name)
    {
        return parameters.FirstOrDefault(parameter =>
            parameter is { In: ParameterLocation.Header }
            && string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase)
        );
    }

    private static OpenApiParameter _CreateHeaderParameter(string name, bool required, string description)
    {
        return new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Header,
            Required = required,
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
    }
}
