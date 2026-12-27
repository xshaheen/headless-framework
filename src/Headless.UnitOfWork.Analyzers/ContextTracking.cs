// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Reads what one call does to a <c>DbContext</c>'s change tracker: it leaves entities tracked, it clears them, or it begins
/// a unit of work. Only a context held in a local, a parameter, or a member of the current instance is followed.
/// </summary>
internal sealed class ContextTracking(
    INamedTypeSymbol factoryType,
    INamedTypeSymbol contextType,
    INamedTypeSymbol setType,
    INamedTypeSymbol changeTrackerType
)
{
    private static readonly ImmutableHashSet<string> _RunMembers =
    [
        "RunAsync",
        "RunOrConflictAsync",
        "RunOrResolveAsync",
    ];

    private static readonly ImmutableHashSet<string> _TrackingMembers =
    [
        "Add",
        "AddAsync",
        "AddRange",
        "AddRangeAsync",
        "Attach",
        "AttachRange",
        "Update",
        "UpdateRange",
        "Remove",
        "RemoveRange",
        "Find",
        "FindAsync",
    ];

    // The operators that run a query and hand back entities. One that returns a count or a flag tracks nothing.
    private static readonly ImmutableHashSet<string> _MaterializingMembers =
    [
        "Load",
        "LoadAsync",
        "ToList",
        "ToListAsync",
        "ToArray",
        "ToArrayAsync",
        "ToDictionary",
        "ToDictionaryAsync",
        "ToHashSet",
        "ToHashSetAsync",
        "First",
        "FirstAsync",
        "FirstOrDefault",
        "FirstOrDefaultAsync",
        "Single",
        "SingleAsync",
        "SingleOrDefault",
        "SingleOrDefaultAsync",
        "Last",
        "LastAsync",
        "LastOrDefault",
        "LastOrDefaultAsync",
    ];

    /// <summary>Whether a call may begin a unit of work on a context, told from its name and the type it is called on.</summary>
    public bool IsRun(IInvocationOperation invocation) =>
        _RunMembers.Contains(invocation.TargetMethod.Name)
        && SymbolEqualityComparer.Default.Equals(InvocationShape.ExtendedType(invocation.TargetMethod), factoryType);

    /// <summary>The context a <see cref="IsRun"/> call begins its unit on, or <see langword="null"/> when it is not followed.</summary>
    public ISymbol? RunContext(IInvocationOperation run, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        foreach (var argument in run.Arguments)
        {
            if (_IsContext(argument.Parameter?.Type))
            {
                return _Context(argument.Value, captures);
            }
        }

        return null;
    }

    /// <summary>The context a <c>db.ChangeTracker.Clear()</c> call empties, or <see langword="null"/> for any other call.</summary>
    public ISymbol? ClearedContext(
        IInvocationOperation invocation,
        ImmutableDictionary<CaptureId, IOperation> captures
    ) =>
        string.Equals(invocation.TargetMethod.Name, "Clear", StringComparison.Ordinal)
        && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, changeTrackerType)
        && _Unwrap(invocation.Instance, captures) is IPropertyReferenceOperation tracker
            ? _Context(tracker.Instance, captures)
            : null;

    /// <summary>The context a call leaves tracking entities, or <see langword="null"/> when it is not known to.</summary>
    public ISymbol? TrackedContext(IInvocationOperation invocation, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        var name = invocation.TargetMethod.Name;
        var isWrite = _TrackingMembers.Contains(name);
        var isSave = name.StartsWith("SaveChanges", StringComparison.Ordinal);
        var isRead = _MaterializingMembers.Contains(name);

        if (!isWrite && !isSave && !isRead)
        {
            return null;
        }

        var receiver = InvocationShape.Receiver(invocation);

        if (isRead)
        {
            return _QueriedContext(receiver, captures);
        }

        // Saved entities stay tracked, so a save counts even when the write that led to it is out of sight.
        return _Context(receiver, captures) ?? (isWrite ? _SetContext(receiver, captures) : null);
    }

    /// <summary>The variable or member an expression reads, when that is a context the analysis can follow.</summary>
    public ISymbol? ContextTarget(IOperation target) => _Context(target, []);

    /// <summary>
    /// The context behind a query that returns its set's own entities. A projection to another type tracks no entity the
    /// analysis can be sure of, and <c>AsNoTracking</c> tracks none.
    /// </summary>
    private ISymbol? _QueriedContext(IOperation? query, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        var current = _Unwrap(query, captures);
        var element = _ElementType(current?.Type);

        while (current is IInvocationOperation call && _SetContext(call, captures) is null)
        {
            if (call.TargetMethod.Name.StartsWith("AsNoTracking", StringComparison.Ordinal))
            {
                return null;
            }

            current = _Unwrap(InvocationShape.Receiver(call), captures);
        }

        return element is not null && SymbolEqualityComparer.Default.Equals(element, _ElementType(current?.Type))
            ? _SetContext(current, captures)
            : null;
    }

    /// <summary>The context of <c>db.Orders</c> or <c>db.Set&lt;Order&gt;()</c>.</summary>
    private ISymbol? _SetContext(IOperation? set, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        var current = _Unwrap(set, captures);

        if (!SymbolEqualityComparer.Default.Equals(current?.Type?.OriginalDefinition, setType))
        {
            return null;
        }

        return current switch
        {
            IPropertyReferenceOperation property => _Context(property.Instance, captures),
            IInvocationOperation call => _Context(call.Instance, captures),
            _ => null,
        };
    }

    private ISymbol? _Context(IOperation? operation, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        var current = _Unwrap(operation, captures);

        if (!_IsContext(current?.Type))
        {
            return null;
        }

        return current switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IMemberReferenceOperation { Instance: null or IInstanceReferenceOperation } member => member.Member,
            _ => null,
        };
    }

    private static IOperation? _Unwrap(IOperation? operation, ImmutableDictionary<CaptureId, IOperation> captures)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    break;
                // The flow graph holds a receiver in a capture when a later argument branches, as in db.Add(a ?? b).
                case IFlowCaptureReferenceOperation reference when captures.TryGetValue(reference.Id, out var value):
                    operation = value;
                    break;
                default:
                    return operation;
            }
        }
    }

    private bool _IsContext(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, contextType))
            {
                return true;
            }
        }

        return type is ITypeParameterSymbol parameter && parameter.ConstraintTypes.Any(_IsContext);
    }

    private static ITypeSymbol? _ElementType(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeArguments.Length: > 0 } named ? named.TypeArguments[0] : null;
}
