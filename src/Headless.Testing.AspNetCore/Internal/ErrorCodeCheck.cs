// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.AspNetCore.Internal.ErrorCodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal;

/// <summary>Compares the error codes the endpoints declare with the codes their code can create.</summary>
internal sealed class ErrorCodeCheck
{
    private static readonly HashSet<string> _CommonCodes =
    [
        with(StringComparer.Ordinal),
        .. CodeAssembly.Of(typeof(Error).Assembly).Errors.Select(static x => x.Code),
    ];

    private readonly EndpointAssertionOptions _options;
    private readonly HashSet<(string Endpoint, string Code)> _unusedUndeclared;
    private readonly HashSet<(string Endpoint, string Code)> _unusedUnreachable;
    private readonly HashSet<string> _unusedUnseen;
    private readonly SortedSet<string> _undeclared = [with(StringComparer.Ordinal)];
    private readonly SortedSet<string> _unreachable = [with(StringComparer.Ordinal)];
    private readonly SortedDictionary<string, string> _unseen = [with(StringComparer.Ordinal)];

    private ErrorCodeCheck(EndpointAssertionOptions options)
    {
        _options = options;
        _unusedUndeclared = [.. options.AllowedUndeclared];
        _unusedUnreachable = [.. options.AllowedUnreachable];
        _unusedUnseen = [with(StringComparer.Ordinal), .. options.AllowedUnseen];
    }

    /// <summary>Lists what the assertion reports, one line for each finding.</summary>
    public static ErrorCodeFindings Find(
        IReadOnlyList<Endpoint> endpoints,
        IServiceProvider services,
        EndpointAssertionOptions options
    )
    {
        var check = new ErrorCodeCheck(options);

        if (options.WalkedAssemblies.Count == 0)
        {
            return check._Report([]);
        }

        var scope = services.CreateAsyncScope();

        try
        {
            var handled = endpoints
                .Where(static x =>
                    x.Metadata.GetMetadata<ISuppressMatchingMetadata>() is not { SuppressMatching: true }
                )
                .Select(static x => (Endpoint: x, Handler: _HandlerOf(x)))
                .Where(static x => x.Handler is not null)
                .ToArray();
            var (walk, roots) = CodeWalk.Run(
                options.WalkedAssemblies,
                new HostServices(scope.ServiceProvider),
                [.. handled.Select(static x => x.Handler!.Value)]
            );

            for (var index = 0; index < handled.Length; index++)
            {
                check._Compare(handled[index].Endpoint, roots[index]);
            }

            return check._Report(
                walk.Outside.Select(static x => $"{x.Key.GetName().Name}, called by {x.Value.Name}")
                    .Order(StringComparer.Ordinal)
            );
        }
        finally
        {
            // Some services can only be disposed asynchronously, and the assertion itself is synchronous.
#pragma warning disable MA0042, VSTHRD002 // Task.Run leaves no synchronization context the wait could block.
            Task.Run(() => scope.DisposeAsync().AsTask()).GetAwaiter().GetResult();
#pragma warning restore MA0042, VSTHRD002
        }
    }

    private static CodeLocation? _HandlerOf(Endpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action)
        {
            return new(action.MethodInfo, action.ControllerTypeInfo.AsType());
        }

        var method = endpoint.Metadata.GetMetadata<MethodInfo>() ?? endpoint.RequestDelegate?.Method;

        return method is null ? null : new(method);
    }

    private void _Compare(Endpoint endpoint, CodeNode root)
    {
        var name = EndpointAssertions.Describe(endpoint);
        var (errors, unseen, callers) = _Reach(root);
        var declared = endpoint.Metadata.GetOrderedMetadata<ProducesErrorCodeAttribute>().Select(static x => x.Code);

        // A framework feature describes its own answers this way.
        var described = endpoint
            .Metadata.GetOrderedMetadata<HttpContractMetadata>()
            .SelectMany(static x => x.Responses)
            .SelectMany(static x => x.ErrorCodes);
        HashSet<string> known = [with(StringComparer.Ordinal), .. declared, .. described, .. _CommonCodes];

        foreach (var (code, (node, error)) in errors)
        {
            if (known.Contains(code))
            {
                continue;
            }

            if (_options.AllowedUndeclared.Contains((name, code)))
            {
                _unusedUndeclared.Remove((name, code));
                continue;
            }

            _undeclared.Add(
                $"{name}: {code} through {_PathTo(node, callers, error.Name)}. Add {_Declaration(endpoint, error)}."
            );
        }

        foreach (var node in unseen)
        {
            // The lambdas of one mapping method share its name, so an endpoint's own code goes by the endpoint.
            var isOwn =
                root.Location.Method.Name is ['<', ..] && string.Equals(node.Name, root.Name, StringComparison.Ordinal);
            var caller = isOwn ? name : node.Name;

            if (_options.AllowedUnseen.Contains(caller))
            {
                _unusedUnseen.Remove(caller);
                continue;
            }

            foreach (var problem in node.Unseen)
            {
                _unseen.TryAdd(
                    $"{caller}: {problem}.",
                    isOwn ? string.Empty : $" Reached by {name} through {_PathTo(node, callers)}."
                );
            }
        }

        foreach (var code in declared.Distinct(StringComparer.Ordinal))
        {
            // What answers the code may be behind a call the walk could not follow.
            if (errors.ContainsKey(code) || _CommonCodes.Contains(code) || unseen.Count > 0)
            {
                continue;
            }

            if (_options.AllowedUnreachable.Contains((name, code)))
            {
                _unusedUnreachable.Remove((name, code));
            }
            else if (!PackageErrorCodes.Contains(code, _options.WalkedAssemblies))
            {
                // A framework helper sends the request itself, so the code the application wrote starts one step later.
                var start = _IsWritten(root) ? root : root.Next.FirstOrDefault(_IsWritten) ?? root;
                _unreachable.Add($"{name}: {code}, looked for from {start.Name}");
            }
        }
    }

    private static Reached _Reach(CodeNode root)
    {
        var errors = new Dictionary<string, (CodeNode Node, CreatedError Error)>(StringComparer.Ordinal);
        var unseen = new List<CodeNode>();
        var callers = new Dictionary<CodeNode, CodeNode?> { [root] = null };
        var queue = new Queue<CodeNode>([root]);

        // Breadth first, so the path a failure shows is the shortest one.
        while (queue.TryDequeue(out var node))
        {
            foreach (var error in node.Errors)
            {
                errors.TryAdd(error.Code, (node, error));
            }

            if (node.Unseen.Count > 0)
            {
                unseen.Add(node);
            }

            foreach (var next in node.Next)
            {
                if (callers.TryAdd(next, node))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return new(errors, unseen, callers);
    }

    private bool _IsWritten(CodeNode node) => _options.WalkedAssemblies.Contains(node.Location.Method.Module.Assembly);

    private string _PathTo(CodeNode? node, Dictionary<CodeNode, CodeNode?> callers, string? last = null)
    {
        var names = new List<string>();

        if (last is not null)
        {
            names.Add(last);
        }

        for (; node is not null; node = callers[node])
        {
            // A lambda has the name of the method around it, and the framework's own helper means nothing to the reader.
            if (
                names.Count == 0
                || (_IsWritten(node) && !string.Equals(names[^1], node.Name, StringComparison.Ordinal))
            )
            {
                names.Add(node.Name);
            }
        }

        names.Reverse();

        return string.Join(" → ", names);
    }

    private string _Declaration(Endpoint endpoint, CreatedError error)
    {
        var kind = error.Type;

        // An application's own error answers as the kind it derives from, unless the host maps it to another status.
        while (kind.Assembly != typeof(Error).Assembly && kind.BaseType is { } parent)
        {
            kind = parent;
        }

        var (status, errorKind) = kind.Name switch
        {
            nameof(InvalidRequestError) => (
                nameof(StatusCodes.Status400BadRequest),
                ResourceCatalogErrorKind.InvalidRequest
            ),
            nameof(UnauthenticatedError) => (
                nameof(StatusCodes.Status401Unauthorized),
                ResourceCatalogErrorKind.Unauthenticated
            ),
            nameof(ForbiddenError) => (nameof(StatusCodes.Status403Forbidden), ResourceCatalogErrorKind.Forbidden),
            nameof(NotFoundError) => (nameof(StatusCodes.Status404NotFound), ResourceCatalogErrorKind.NotFound),
            nameof(PreconditionFailedError) => (
                nameof(StatusCodes.Status412PreconditionFailed),
                ResourceCatalogErrorKind.PreconditionFailed
            ),
            nameof(RateLimitedError) => (
                nameof(StatusCodes.Status429TooManyRequests),
                ResourceCatalogErrorKind.RateLimited
            ),
            nameof(UnavailableError) => (
                nameof(StatusCodes.Status503ServiceUnavailable),
                ResourceCatalogErrorKind.Unavailable
            ),
            _ => (nameof(StatusCodes.Status409Conflict), ResourceCatalogErrorKind.Conflict),
        };
        var entry = _options
            .WalkedAssemblies.SelectMany(static x => CodeAssembly.Of(x).Errors)
            .FirstOrDefault(x => string.Equals(x.Code, error.Code, StringComparison.Ordinal));
        var code = (entry is null ? null : _ConstantOf(entry)) ?? $"\"{error.Code}\"";
        var isAction = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null;

        // The catalog gives the code its status, unless the code is created as another kind of error.
        if (entry?.ErrorKind == errorKind)
        {
            return isAction ? $"[ProducesErrorCode({code})]" : $".ProducesErrorCodes({code})";
        }

        var arguments = $"({nameof(StatusCodes)}.{status}, {code})";

        return isAction ? $"[ProducesErrorCode{arguments}]" : $".ProducesErrorCode{arguments}";
    }

    // OrderErrors.Codes.Closed, as code that imports the namespace of the catalog writes it. A catalog written by hand can
    // keep its constants anywhere.
    private static string? _ConstantOf(ResourceCatalogEntry entry)
    {
        var name = entry.QualifiedName;
        var end = name.IndexOf(".Codes.", StringComparison.Ordinal);

        return end < 0 ? null : name[(name.AsSpan(0, end).LastIndexOf('.') + 1)..];
    }

    private ErrorCodeFindings _Report(IEnumerable<string> outside)
    {
        return new(
            _undeclared,
            _unreachable,
            _unseen.Select(static x => x.Key + x.Value),
            outside,
            [
                .. _unusedUndeclared.Select(static x => $"AllowUndeclared(\"{x.Endpoint}\", \"{x.Code}\")"),
                .. _unusedUnreachable.Select(static x => $"AllowUnreachable(\"{x.Endpoint}\", \"{x.Code}\")"),
                .. _unusedUnseen.Select(static x => $"AllowUnseenCalls(\"{x}\")"),
            ]
        );
    }

    /// <summary>What an endpoint reaches.</summary>
    /// <param name="Errors">Each code with the node that creates it.</param>
    /// <param name="Unseen">The nodes with a call the walk could not follow.</param>
    /// <param name="Callers">Each node with the one that led to it.</param>
    private sealed record Reached(
        Dictionary<string, (CodeNode Node, CreatedError Error)> Errors,
        List<CodeNode> Unseen,
        Dictionary<CodeNode, CodeNode?> Callers
    );
}

/// <summary>The lines the assertion reports about error codes.</summary>
/// <param name="Undeclared">The codes an endpoint can answer but does not declare.</param>
/// <param name="Unreachable">The codes an endpoint declares but cannot answer.</param>
/// <param name="Unseen">The calls the walk could not follow.</param>
/// <param name="Outside">The assemblies that can create errors but were not named.</param>
/// <param name="Stale">The allowances that excuse nothing.</param>
internal sealed record ErrorCodeFindings(
    IEnumerable<string> Undeclared,
    IEnumerable<string> Unreachable,
    IEnumerable<string> Unseen,
    IEnumerable<string> Outside,
    IEnumerable<string> Stale
);
