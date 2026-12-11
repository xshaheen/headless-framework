// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json.Nodes;
using Headless.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds <c>x-headless-entity-tag-source</c> to each operation that takes an <c>If-Match</c> header: the
/// <c>operationId</c> of the <c>GET</c> on the same path, the read whose <c>ETag</c> the write sends back.
/// </summary>
/// <remarks>
/// Paths match by template with the parameter names ignored, so <c>/notes/{id}</c> and <c>/notes/{noteId}</c> are one
/// resource; when two reads share a template, the one that documents an <c>ETag</c> response header wins. The read need
/// not document the header itself: an untyped result (<c>Results.Ok(...)</c>) hides the body type the header is
/// documented from, while the entity-tag filter still writes it. When the path has no <c>GET</c>, the operation gets no
/// extension: a client must then find the tag itself, and the read is never guessed from a parent or sibling path. It
/// runs after <see cref="OperationIdDeduplicationTransformer"/>, so it names the id the document publishes.
/// </remarks>
internal sealed class EntityTagSourceTransformer : IOpenApiDocumentTransformer
{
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

        var reads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (path, item) in paths)
        {
            if (
                item.Operations?.TryGetValue(HttpMethod.Get, out var read) is not true
                || string.IsNullOrEmpty(read.OperationId)
            )
            {
                continue;
            }

            // Two paths that differ only in parameter names share a template; the read that documents its ETag wins.
            var template = _Template(path);

            if (!reads.ContainsKey(template) || _ReturnsEntityTag(read))
            {
                reads[template] = read.OperationId;
            }
        }

        foreach (var (path, item) in paths)
        {
            if (item.Operations is null || !reads.TryGetValue(_Template(path), out var source))
            {
                continue;
            }

            foreach (var (method, operation) in item.Operations)
            {
                if (method == HttpMethod.Get || !_TakesIfMatch(operation))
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

    private static bool _ReturnsEntityTag(OpenApiOperation operation)
    {
        return operation.Responses?.Any(response =>
            response.Key.StartsWith('2')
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
