// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>
/// Walks the syntax of the project once for every scan that looks for a shape. A provider of its own for each scan would
/// walk every file again.
/// </summary>
/// <remarks>
/// Each value a scan finds compares by value, so an edit reaches only the steps behind the scan whose values it changes.
/// </remarks>
internal sealed class SyntaxScan
{
    private readonly List<Scan> _scans = [];
    private readonly IncrementalValuesProvider<Found> _found;

    public SyntaxScan(IncrementalGeneratorInitializationContext context)
    {
        // The pipeline runs after every section asked for its scan, so both functions see the whole list.
        _found = context
            .SyntaxProvider.CreateSyntaxProvider(_IsCandidate, _Read)
            .SelectMany(static (found, _) => found);
    }

    /// <summary>The values that <paramref name="read"/> makes of the nodes that <paramref name="isCandidate"/> lets through.</summary>
    /// <param name="isCandidate">Looks at the syntax alone, for every node of the project.</param>
    /// <param name="read">Reads one node, or returns <see langword="null"/> to leave it out.</param>
    public IncrementalValuesProvider<T> Find<T>(
        Func<SyntaxNode, CancellationToken, bool> isCandidate,
        Func<GeneratorSyntaxContext, CancellationToken, T?> read
    )
        where T : class, IEquatable<T>
    {
        var index = _scans.Count;
        _scans.Add(new Scan(isCandidate, read));

        return _found.Where(found => found.Scan == index).Select(static (found, _) => (T)found.Value);
    }

    private bool _IsCandidate(SyntaxNode node, CancellationToken cancellationToken)
    {
        foreach (var scan in _scans)
        {
            if (scan.IsCandidate(node, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    // Two scans can want the same node: a call can register a class and send a request.
    private EquatableArray<Found> _Read(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        List<Found>? found = null;

        for (var i = 0; i < _scans.Count; i++)
        {
            if (
                _scans[i].IsCandidate(context.Node, cancellationToken)
                && _scans[i].Read(context, cancellationToken) is { } value
            )
            {
                (found ??= []).Add(new Found(i, value));
            }
        }

        return found?.ToEquatableArray() ?? EquatableArray<Found>.Empty;
    }

    private sealed record Scan(
        Func<SyntaxNode, CancellationToken, bool> IsCandidate,
        Func<GeneratorSyntaxContext, CancellationToken, object?> Read
    );

    private sealed record Found(int Scan, object Value);
}
