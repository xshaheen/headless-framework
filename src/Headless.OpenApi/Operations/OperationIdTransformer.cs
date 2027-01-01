// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>Gives every operation an operation id, so generated clients get stable method names.</summary>
/// <remarks>
/// An explicit <see cref="OperationIdAttribute"/> (<c>[OperationId]</c> or <c>WithOperationId(...)</c>) wins over
/// everything below, including the id the native generator set from a route or endpoint name: an endpoint name must be
/// unique across the app, while an explicit id may repeat across documents.
/// The native generator sets an id only from a route or endpoint name. This fills the rest: an MVC action gets the
/// name of its HTTP method attribute when one is set, else <c>{Controller}_{Action}</c> without an <c>Async</c>
/// suffix. A Minimal API endpoint gets the name of the request that <c>MapPost&lt;TRequest&gt;</c> or a sibling sends,
/// else the name of its handler method without an <c>Async</c> suffix, so the client calls the action what the server
/// calls it. A lambda has no name, so its endpoint gets its HTTP method followed by its path segments. A literal segment
/// contributes its words, and a segment that is only a parameter contributes <c>By</c> and the parameter name, without
/// its constraint, default, optional, or catch-all markers: <c>GET /orders/{orderId:guid}/items/{itemId?}</c> becomes
/// <c>GetOrdersByOrderIdItemsByItemId</c>. A parameter that shares a segment with literal text contributes nothing, so
/// <c>GET /v{version}/things/{id}</c> becomes <c>GetVThingsById</c>: such a parameter is a prefix every operation of a
/// group shares (an API version, a culture), and naming it would lengthen every id without telling two apart, while a
/// whole-segment parameter is what separates <c>GetThingsById</c> from the <c>GetThings</c> list. Once the document is
/// complete, handlers that share a name take their path's id, and ids that still repeat are numbered as a last resort,
/// but an explicit id is never renumbered (see
/// <see cref="OperationIdDeduplicationTransformer"/>).
/// </remarks>
internal sealed class OperationIdTransformer : IOpenApiOperationTransformer
{
    // Marks the operations whose id the author pinned, so the document-level pass can tell them from derived ids.
    // Operation metadata is never serialized.
    private const string _ExplicitIdKey = "Headless:ExplicitOperationId";

    // The id an operation named after its handler takes when another operation of the document has the same name.
    private const string _RouteIdKey = "Headless:RouteOperationId";

    private static readonly char[] _WordSeparators = ['-', '_', '.', '~'];

    /// <summary>Whether <paramref name="operation"/> carries an id set by <see cref="OperationIdAttribute"/>.</summary>
    public static bool HasExplicitId(OpenApiOperation operation)
    {
        return operation.Metadata?.TryGetValue(_ExplicitIdKey, out var value) == true && value is true;
    }

    /// <summary>
    /// The path-derived id of an <paramref name="operation"/> named after its handler, or <see langword="null"/> when its
    /// name came from elsewhere.
    /// </summary>
    public static string? GetRouteId(OpenApiOperation operation)
    {
        return operation.Metadata?.TryGetValue(_RouteIdKey, out var value) == true ? value as string : null;
    }

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var description = context.Description;

        // The endpoint's own convention follows its route group's in the metadata, so the last one is the innermost.
        var explicitId = description.GetEndpointMetadata().OfType<OperationIdAttribute>().LastOrDefault();

        if (explicitId is not null)
        {
            operation.OperationId = explicitId.OperationId;
            operation.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
            operation.Metadata[_ExplicitIdKey] = true;

            return Task.CompletedTask;
        }

        if (!string.IsNullOrEmpty(operation.OperationId))
        {
            return Task.CompletedTask;
        }

        if (description.ActionDescriptor is ControllerActionDescriptor action)
        {
            operation.OperationId = _GetHttpAttributeName(action, description.HttpMethod)
                ?? $"{action.ControllerName}_{_TrimAsyncSuffix(action.ActionName)}";

            return Task.CompletedTask;
        }

        var metadata = description.GetEndpointMetadata();

        if (metadata.OfType<IRouteNameMetadata>().FirstOrDefault()?.RouteName is { } routeName)
        {
            operation.OperationId = routeName;

            return Task.CompletedTask;
        }

        var routeId = _FromRoute(description.HttpMethod, description.RelativePath);

        if (_GetHandlerName(metadata) is { } handlerName)
        {
            operation.OperationId = handlerName;
            operation.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
            operation.Metadata[_RouteIdKey] = routeId;
        }
        else
        {
            operation.OperationId = routeId;
        }

        return Task.CompletedTask;
    }

    private static string? _GetHandlerName(IReadOnlyList<object> metadata)
    {
        var name = metadata.OfType<RequestNameMetadata>().LastOrDefault()?.Name
            ?? metadata.OfType<MethodInfo>().LastOrDefault()?.Name;

        // The compiler names a lambda or a local function with characters no identifier has, and a generic request with
        // a backtick.
        if (name is null || !name.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_'))
        {
            return null;
        }

        name = _TrimAsyncSuffix(name.TrimStart('_'));

        return name.Length == 0 ? null : name;
    }

    private static string? _GetHttpAttributeName(ControllerActionDescriptor action, string? httpMethod)
    {
        return action
            .MethodInfo.GetCustomAttributes<HttpMethodAttribute>()
            .FirstOrDefault(attribute =>
                !string.IsNullOrWhiteSpace(attribute.Name)
                && (httpMethod is null || attribute.HttpMethods.Contains(httpMethod, StringComparer.OrdinalIgnoreCase))
            )
            ?.Name;
    }

    private static string _TrimAsyncSuffix(string actionName)
    {
        return actionName.EndsWith("Async", StringComparison.Ordinal) ? actionName[..^"Async".Length] : actionName;
    }

    private static string _FromRoute(string? httpMethod, string? relativePath)
    {
        var builder = new StringBuilder();
        _AppendPascal(builder, (httpMethod ?? "Get").ToLowerInvariant());

        foreach (var segment in _ParseSegments(relativePath))
        {
            var literalStart = builder.Length;

            foreach (var literal in segment.Parts.OfType<RoutePatternLiteralPart>())
            {
                _AppendWords(builder, literal.Content);
            }

            if (builder.Length > literalStart)
            {
                continue;
            }

            foreach (var parameter in segment.Parts.OfType<RoutePatternParameterPart>())
            {
                builder.Append("By");
                _AppendWords(builder, parameter.Name);
            }
        }

        return builder.ToString();
    }

    private static IReadOnlyList<RoutePatternPathSegment> _ParseSegments(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return [];
        }

        try
        {
            return RoutePatternFactory.Parse(relativePath).PathSegments;
        }
        catch (RoutePatternException)
        {
            // The path came from a route pattern, so this only guards a hand-built description; its literal
            // segments still name the operation.
            return
            [
                .. relativePath
                    .Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Where(segment => segment.IndexOfAny(['{', '}']) < 0)
                    .Select(segment => RoutePatternFactory.Segment(RoutePatternFactory.LiteralPart(segment))),
            ];
        }
    }

    private static void _AppendWords(StringBuilder builder, string text)
    {
        foreach (var word in text.Split(_WordSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            _AppendPascal(builder, word);
        }
    }

    private static void _AppendPascal(StringBuilder builder, string word)
    {
        var start = builder.Length;

        foreach (var character in word)
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(builder.Length == start ? char.ToUpperInvariant(character) : character);
            }
        }
    }
}
