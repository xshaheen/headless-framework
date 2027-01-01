// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json.Nodes;
using Headless.Api;
using Headless.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds <c>x-headless-entity-tag-source</c> to an <c>If-Match</c> write from its declaration or a same-path read.
/// </summary>
/// <remarks>
/// Paths match by template with the parameter names ignored, so <c>/notes/{id}</c> and <c>/notes/{noteId}</c> are one
/// resource. Inference requires a <c>GET</c> that documents an <c>ETag</c> header on a successful response. It runs after
/// <see cref="OperationIdDeduplicationTransformer"/>, so it names the id the document publishes.
/// </remarks>
internal sealed class EntityTagSourceTransformer : IOpenApiOperationTransformer, IOpenApiDocumentTransformer
{
    // Operation metadata carries declarations to the completed document without serializing them.
    private const string _DeclaredSourceKey = "Headless:DeclaredEntityTagSource";

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var declaration = context.Description.GetEndpointMetadata().OfType<IEntityTagSourceMetadata>().LastOrDefault();

        if (declaration is not null)
        {
            (operation.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal))[_DeclaredSourceKey] =
                declaration.OperationId;
        }

        return Task.CompletedTask;
    }

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (document.Paths is not { Count: > 0 } paths)
        {
            return Task.CompletedTask;
        }

        var readIds = new HashSet<string>(StringComparer.Ordinal);
        // A null value marks a template shared by multiple distinct GET paths returning an ETag, so inference never guesses.
        var readsByTemplate = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (path, item) in paths)
        {
            if (
                item.Operations?.TryGetValue(HttpMethod.Get, out var read) is not true
                || string.IsNullOrEmpty(read.OperationId)
            )
            {
                continue;
            }

            readIds.Add(read.OperationId);
            var template = _Template(path);

            if (_ReturnsEntityTag(read))
            {
                if (!readsByTemplate.TryAdd(template, read.OperationId))
                {
                    readsByTemplate[template] = null;
                }
            }
        }

        foreach (var (path, item) in paths)
        {
            if (item.Operations is null)
            {
                continue;
            }

            var writeTemplate = _Template(path);
            var inferredSource =
                item.Operations.TryGetValue(HttpMethod.Get, out var exactRead)
                && !string.IsNullOrEmpty(exactRead.OperationId)
                && _ReturnsEntityTag(exactRead)
                    ? exactRead.OperationId
                    : readsByTemplate.GetValueOrDefault(writeTemplate);

            foreach (var (method, operation) in item.Operations)
            {
                if (method == HttpMethod.Get || !_TakesIfMatch(operation))
                {
                    continue;
                }

                var source = _ResolveSource(operation, inferredSource, readIds);

                if (source is null)
                {
                    continue;
                }

                (operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal))[
                    ClientSemanticExtensions.EntityTagSource
                ] = new JsonNodeExtension(JsonValue.Create(source));
            }
        }

        return Task.CompletedTask;
    }

    private static string? _ResolveSource(OpenApiOperation operation, string? inferredSource, HashSet<string> readIds)
    {
        if (
            operation.Metadata?.TryGetValue(_DeclaredSourceKey, out var declared) != true
            || declared is not string declaredId
        )
        {
            return inferredSource;
        }

        // A surface can exclude the declared GET. Substituting another read could give the client a different tag.
        return readIds.Contains(declaredId) ? declaredId : null;
    }

    private static bool _ReturnsEntityTag(OpenApiOperation operation)
    {
        return operation.Responses?.Any(response =>
            response.Key.StartsWith('2', StringComparison.Ordinal)
            && response.Value.Headers?.Keys.Any(name =>
                string.Equals(name, HttpHeaderNames.ETag, StringComparison.OrdinalIgnoreCase)
            )
                is true
        )
            is true;
    }

    private static bool _TakesIfMatch(OpenApiOperation operation)
    {
        return operation.Parameters?.Any(parameter =>
            parameter.In == ParameterLocation.Header
            && string.Equals(parameter.Name, HttpHeaderNames.IfMatch, StringComparison.OrdinalIgnoreCase)
        )
            is true;
    }

    // Replaces each {parameter} segment with {}, so the comparison ignores parameter names.
    private static string _Template(string path)
    {
        var template = new StringBuilder(path.Length);
        var inParameter = false;

        foreach (var c in path.TrimEnd('/'))
        {
            if (c == '{')
            {
                inParameter = true;
                template.Append("{}");
            }
            else if (c == '}')
            {
                inParameter = false;
            }
            else if (!inParameter)
            {
                template.Append(c);
            }
        }

        return template.ToString();
    }
}
