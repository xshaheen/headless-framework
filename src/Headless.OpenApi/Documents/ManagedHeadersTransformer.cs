// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Asp.Versioning;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Declares the request headers the client sets on every call once, as the document's <c>x-headless-managed-headers</c>
/// extension, and removes them from each operation's parameters.
/// </summary>
/// <remarks>
/// Today that is the API-version header, when the application reads the version from a header: the header names come
/// from <see cref="ApiVersioningOptions.ApiVersionReader"/>, the reader that resolves the version of each request. A
/// generated client sets it once, in its transport, instead of asking every call for it. An application that reads the
/// version only from the query string, the URL, or the media type gets no extension and keeps its parameters.
/// </remarks>
internal sealed class ManagedHeadersTransformer : IOpenApiDocumentTransformer
{
    /// <summary>The <c>purpose</c> of a header that carries the requested API version.</summary>
    public const string ApiVersionPurpose = "api-version";

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var reader = context.ApplicationServices.GetService<IOptions<ApiVersioningOptions>>()?.Value.ApiVersionReader;
        var names = _HeaderNames(reader);

        if (names.Count == 0)
        {
            return Task.CompletedTask;
        }

        var managed = new JsonArray();

        foreach (var name in names)
        {
            managed.Add(new JsonObject { ["name"] = name, ["purpose"] = ApiVersionPurpose });
        }

        (document.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal))[
            ClientSemanticExtensions.ManagedHeaders
        ] = new JsonNodeExtension(managed);

        foreach (var item in document.Paths?.Values ?? Enumerable.Empty<IOpenApiPathItem>())
        {
            if (item is OpenApiPathItem { Parameters: { } shared })
            {
                _RemoveHeaders(shared, names);
            }

            foreach (var operation in item.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>())
            {
                if (operation.Parameters is { } parameters)
                {
                    _RemoveHeaders(parameters, names);
                }
            }
        }

        return Task.CompletedTask;
    }

    private static List<string> _HeaderNames(IApiVersionReader? reader)
    {
        if (reader is null)
        {
            return [];
        }

        // Asp.Versioning's GetParameterNames returns nothing when exactly one name matches, so the names are collected
        // here from the reader's own description.
        var headers = new HeaderCollector();
        reader.AddParameters(headers);

        return headers.Names;
    }

    private static void _RemoveHeaders(IList<IOpenApiParameter> parameters, IReadOnlyCollection<string> names)
    {
        for (var i = parameters.Count - 1; i >= 0; i--)
        {
            var parameter = parameters[i];

            if (
                parameter.In == ParameterLocation.Header
                && names.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase)
            )
            {
                parameters.RemoveAt(i);
            }
        }
    }

    private sealed class HeaderCollector : IApiVersionParameterDescriptionContext
    {
        public List<string> Names { get; } = [];

        public void AddParameter(string name, ApiVersionParameterLocation location)
        {
            if (
                location == ApiVersionParameterLocation.Header
                && !string.IsNullOrWhiteSpace(name)
                && !Names.Contains(name, StringComparer.OrdinalIgnoreCase)
            )
            {
                Names.Add(name);
            }
        }
    }
}
