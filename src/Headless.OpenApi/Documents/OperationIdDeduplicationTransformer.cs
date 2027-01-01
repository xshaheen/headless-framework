// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Keeps operation ids unique within a document by numbering repeats of a derived id (<c>Orders_Get</c>,
/// <c>Orders_Get2</c>, ...), and refuses a document in which two operations carry the same explicit id.
/// </summary>
/// <remarks>
/// Two MVC overloads, or two endpoints sharing a name, produce the same id. A duplicate id makes generated clients
/// collide or drop an operation. Minimal API handlers that share a name, such as <c>GetById</c> in two groups, all take
/// the id of their path instead, so each id says which one it is. The second and later uses of any other derived id get
/// the first free numeric suffix, in path order. An explicit id (<c>[OperationId]</c>, <c>WithOperationId(...)</c>) is a
/// name the author pinned so a generated client keeps its method name: it is never renumbered, a derived id that
/// collides with it yields instead, and two explicit ids that collide fail the document, because numbering either one
/// would rename a client method whenever an endpoint is added in front of it.
/// </remarks>
internal sealed class OperationIdDeduplicationTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (document.Paths is null)
        {
            return Task.CompletedTask;
        }

        var operations = document
            .Paths.Where(path => path.Value.Operations is not null)
            .SelectMany(path =>
                path.Value.Operations!.Select(entry => (Path: path.Key, Method: entry.Key, Operation: entry.Value))
            )
            .Where(entry => !string.IsNullOrEmpty(entry.Operation.OperationId))
            .ToList();

        var explicitIds = operations
            .Where(entry => OperationIdTransformer.HasExplicitId(entry.Operation))
            .GroupBy(entry => entry.Operation.OperationId!, StringComparer.Ordinal)
            .ToList();

        _ThrowOnRepeatedExplicitIds(explicitIds, context.DocumentName);

        _NameRepeatedHandlersAfterTheirPath(operations.ConvertAll(static entry => entry.Operation));

        var used = new HashSet<string>(
            operations.Select(entry => entry.Operation.OperationId!),
            StringComparer.Ordinal
        );
        // Explicit ids are claimed first, so a derived id yields to one wherever it sits in path order.
        var seen = new HashSet<string>(explicitIds.Select(group => group.Key), StringComparer.Ordinal);

        foreach (var (_, _, operation) in operations)
        {
            if (OperationIdTransformer.HasExplicitId(operation))
            {
                continue;
            }

            var id = operation.OperationId!;

            if (seen.Add(id))
            {
                continue;
            }

            var number = 2;

            while (used.Contains(id + number.ToString(CultureInfo.InvariantCulture)))
            {
                number++;
            }

            operation.OperationId = id + number.ToString(CultureInfo.InvariantCulture);
            used.Add(operation.OperationId);
            seen.Add(operation.OperationId);
        }

        return Task.CompletedTask;
    }

    private static void _NameRepeatedHandlersAfterTheirPath(List<OpenApiOperation> operations)
    {
        var repeated = operations
            .GroupBy(operation => operation.OperationId!, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any())
            .SelectMany(group => group)
            .ToList();

        foreach (var operation in repeated)
        {
            operation.OperationId = OperationIdTransformer.GetRouteId(operation) ?? operation.OperationId;
        }
    }

    private static void _ThrowOnRepeatedExplicitIds(
        List<IGrouping<string, (string Path, HttpMethod Method, OpenApiOperation Operation)>> explicitIds,
        string documentName
    )
    {
        var repeated = explicitIds
            .Where(group => group.Skip(1).Any())
            .Select(group =>
                $"'{group.Key}' on "
                + string.Join(", ", group.Select(entry => $"{entry.Method.Method.ToUpperInvariant()} {entry.Path}"))
            )
            .ToList();

        if (repeated.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"OpenAPI document '{documentName}' sets the same explicit operation id on more than one operation: "
                + string.Join("; ", repeated)
                + ". An id set with [OperationId] or WithOperationId(...) must be unique within a document; "
                + "set a distinct id on each endpoint, including each endpoint under a route group that sets one."
        );
    }
}
