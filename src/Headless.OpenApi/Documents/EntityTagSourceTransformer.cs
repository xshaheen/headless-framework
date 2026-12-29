// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Headless.Api;
using Headless.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds <c>x-headless-entity-tag-source</c> to an <c>If-Match</c> write from its declaration or a same-path read.
/// </summary>
/// <remarks>
/// Paths match by template with the parameter names ignored, so <c>/notes/{id}</c> and <c>/notes/{noteId}</c> are one
/// resource. Inference requires a <c>GET</c> that documents an <c>ETag</c> header on a successful response. Declarations
/// may name a published operation id or a concrete MVC controller type and action name. It runs after
/// <see cref="OperationIdDeduplicationTransformer"/>, so it names the id the document publishes.
/// </remarks>
internal sealed class EntityTagSourceTransformer : IOpenApiOperationTransformer, IOpenApiDocumentTransformer
{
    // Operation metadata carries declarations and MVC action identities to the completed document without serializing them.
    private const string _DeclaredSourceKey = "Headless:DeclaredEntityTagSource";
    private const string _ActionIdentityKey = "Headless:EntityTagSourceActionIdentity";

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
                declaration;
        }

        if (
            context.Description.ActionDescriptor is ControllerActionDescriptor
            {
                ControllerTypeInfo: { } controllerTypeInfo
            } action
        )
        {
            (operation.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal))[_ActionIdentityKey] =
                new ActionIdentity(
                    controllerTypeInfo.AsType(),
                    action.MethodInfo,
                    action.MethodInfo?.Name,
                    action.ActionName
                );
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
        var readsByMethodName = new Dictionary<ActionKey, List<MatchedRead>>();
        var readsByActionName = new Dictionary<ActionKey, List<MatchedRead>>();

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

            if (
                read.Metadata?.TryGetValue(_ActionIdentityKey, out var actionIdentity) == true
                && actionIdentity is ActionIdentity identity
            )
            {
                var matchedRead = new MatchedRead(read.OperationId, template, identity.Method);

                if (!string.IsNullOrEmpty(identity.MethodName))
                {
                    _AddRead(
                        readsByMethodName,
                        new ActionKey(identity.ControllerType, identity.MethodName),
                        matchedRead
                    );
                }

                if (!string.IsNullOrEmpty(identity.ActionName))
                {
                    _AddRead(
                        readsByActionName,
                        new ActionKey(identity.ControllerType, identity.ActionName),
                        matchedRead
                    );

                    // When SuppressAsyncSuffixInActionNames is disabled, ActionName keeps "Async"; still match the trimmed name.
                    if (_TryTrimAsyncSuffix(identity.ActionName, out var trimmedActionName))
                    {
                        _AddRead(
                            readsByActionName,
                            new ActionKey(identity.ControllerType, trimmedActionName),
                            matchedRead
                        );
                    }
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

                var source = _ResolveSource(
                    operation,
                    writeTemplate,
                    inferredSource,
                    readIds,
                    readsByMethodName,
                    readsByActionName,
                    context.DocumentName
                );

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

    private static string? _ResolveSource(
        OpenApiOperation operation,
        string writeTemplate,
        string? inferredSource,
        HashSet<string> readIds,
        Dictionary<ActionKey, List<MatchedRead>> readsByMethodName,
        Dictionary<ActionKey, List<MatchedRead>> readsByActionName,
        string documentName
    )
    {
        if (
            operation.Metadata?.TryGetValue(_DeclaredSourceKey, out var declaredSource) == true
            && declaredSource is IEntityTagSourceMetadata declaration
        )
        {
            // A surface can exclude the declared GET. Substituting another read could give the client a different tag.
            if (!string.IsNullOrWhiteSpace(declaration.OperationId))
            {
                return readIds.Contains(declaration.OperationId) ? declaration.OperationId : null;
            }

            if (declaration.ControllerType is not null && !string.IsNullOrWhiteSpace(declaration.ActionName))
            {
                var key = new ActionKey(declaration.ControllerType, declaration.ActionName);

                if (readsByMethodName.TryGetValue(key, out var methodMatches))
                {
                    return _SingleMatch(methodMatches, writeTemplate, key, documentName);
                }

                if (readsByActionName.TryGetValue(key, out var actionMatches))
                {
                    return _SingleMatch(actionMatches, writeTemplate, key, documentName);
                }
            }

            return null;
        }

        return inferredSource;
    }

    private static void _AddRead(Dictionary<ActionKey, List<MatchedRead>> reads, ActionKey key, MatchedRead read)
    {
        if (!reads.TryGetValue(key, out var list))
        {
            list = [];
            reads[key] = list;
        }

        list.Add(read);
    }

    private static string _SingleMatch(
        List<MatchedRead> matches,
        string writeTemplate,
        ActionKey key,
        string documentName
    )
    {
        if (matches.Count == 1)
        {
            return matches[0].OperationId;
        }

        // One GET action with several [HttpGet] routes is one handler, not overloaded methods.
        var firstMethod = matches[0].Method;
        if (firstMethod is not null && matches.TrueForAll(match => match.Method == firstMethod))
        {
            foreach (var match in matches)
            {
                if (string.Equals(match.PathTemplate, writeTemplate, StringComparison.OrdinalIgnoreCase))
                {
                    return match.OperationId;
                }
            }

            return matches[0].OperationId;
        }

        var controllerName = key.ControllerType.FullName ?? key.ControllerType.Name;
        var ids = string.Join(", ", matches.Select(match => match.OperationId));

        throw new InvalidOperationException(
            $"OpenAPI document '{documentName}' has more than one GET action method matching entity tag source "
                + $"'{controllerName}.{key.Name}': {ids}. "
                + "Disambiguate with distinct action method names, or pin the target GET with [OperationId] and reference it with [EntityTagSource(operationId)]."
        );
    }

    private static bool _TryTrimAsyncSuffix(string name, out string trimmed)
    {
        const string suffix = "Async";

        if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
        {
            trimmed = name[..^suffix.Length];
            return true;
        }

        trimmed = name;
        return false;
    }

    private sealed record ActionIdentity(
        Type ControllerType,
        MethodInfo? Method,
        string? MethodName,
        string? ActionName
    );

    private readonly record struct ActionKey(Type ControllerType, string Name);

    private readonly record struct MatchedRead(string OperationId, string PathTemplate, MethodInfo? Method);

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
