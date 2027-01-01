// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Analyzers;

/// <summary>
/// Recognizes a block that owns a transaction: a call such as <c>factory.RunAsync(db, async (unit, ct) =&gt; …)</c>.
/// A block that never uses the unit may leave it out: <c>factory.RunAsync(db, async ct =&gt; …)</c>.
/// Every overload that takes a database is an extension member of <c>IUnitOfWorkFactory</c>. The two overloads the
/// interface declares take none, so they have no transaction to roll back and never run again, and they do not count.
/// </summary>
internal sealed class UnitOfWorkBlock(INamedTypeSymbol factoryType, INamedTypeSymbol unitOfWorkType)
{
    private const string _FactoryMetadataName = "Headless.UnitOfWork.IUnitOfWorkFactory";

    /// <summary>Metadata name of the unit of work every rule starts from.</summary>
    public const string UnitOfWorkMetadataName = "Headless.UnitOfWork.IUnitOfWork";

    public INamedTypeSymbol UnitOfWorkType { get; } = unitOfWorkType;

    /// <summary>Returns <see langword="null"/> when the project references no unit of work.</summary>
    public static UnitOfWorkBlock? Find(Compilation compilation) =>
        compilation.GetTypeByMetadataName(_FactoryMetadataName) is { } factory
        && compilation.GetTypeByMetadataName(UnitOfWorkMetadataName) is { } unit
            ? new UnitOfWorkBlock(factory, unit)
            : null;

    /// <summary>Whether <paramref name="call"/> runs a block that owns a transaction.</summary>
    public bool IsBlock(SemanticModel model, InvocationExpressionSyntax call, CancellationToken cancellationToken) =>
        // Binding is the expensive part, and a call with no argument that could be a delegate never needs it.
        call.ArgumentList.Arguments.Count > 0
        && model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol method
        && _OwnsTransaction(method)
        && (_TakesUnit(method) || _RunsWithoutUnit(method));

    /// <summary>
    /// Whether <paramref name="function"/> is the body of a block that owns a transaction, with the
    /// <paramref name="unit"/> it receives, or <see langword="null"/> when it takes none.
    /// </summary>
    public bool IsBody(
        SemanticModel model,
        AnonymousFunctionExpressionSyntax function,
        out IParameterSymbol? unit,
        CancellationToken cancellationToken
    )
    {
        unit = null;

        if (
            TargetOf(function) is not ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
            || model.GetTypeInfo(function, cancellationToken).ConvertedType is not { } delegateType
            || model.GetSymbolInfo(call, cancellationToken).Symbol is not IMethodSymbol method
            || !_OwnsTransaction(method)
            || model.GetSymbolInfo(function, cancellationToken).Symbol is not IMethodSymbol lambda
        )
        {
            return false;
        }

        if (_UnitParameter(delegateType) is >= 0 and var index)
        {
            unit = index < lambda.Parameters.Length ? lambda.Parameters[index] : null;

            return unit is not null;
        }

        return _RunsWithoutUnit(method) && _TakesOnlyToken(delegateType);
    }

    /// <summary>
    /// Whether <paramref name="method"/> owns a transaction, never gives its block the unit, and takes the block as
    /// <paramref name="parameterType"/>.
    /// </summary>
    public bool IsBodyWithoutUnit(IMethodSymbol method, ITypeSymbol parameterType) =>
        _TakesOnlyToken(parameterType) && _OwnsTransaction(method) && _RunsWithoutUnit(method);

    /// <summary>The node a lambda is given to, such as an argument, past any parentheses or cast around it.</summary>
    public static SyntaxNode? TargetOf(SyntaxNode function)
    {
        var target = function.Parent;

        while (target is ParenthesizedExpressionSyntax or CastExpressionSyntax)
        {
            target = target.Parent;
        }

        return target;
    }

    private bool _OwnsTransaction(IMethodSymbol method) =>
        ExtendedMember.IsExtension(method)
        && SymbolEqualityComparer.Default.Equals(ExtendedMember.TypeOf(method), factoryType);

    private bool _TakesUnit(IMethodSymbol method) =>
        method.Parameters.Any(parameter => _UnitParameter(parameter.Type) >= 0);

    // The other runners also take a delegate with only a token, which runs after the unit rolled back.
    private bool _RunsWithoutUnit(IMethodSymbol method) =>
        method.Name is "RunAsync"
        && !_TakesUnit(method)
        && method.Parameters.Any(parameter => _TakesOnlyToken(parameter.Type));

    private static bool _TakesOnlyToken(ITypeSymbol type) =>
        type is INamedTypeSymbol { DelegateInvokeMethod.Parameters: { Length: 1 } parameters }
        && parameters[0].Type.Name is "CancellationToken";

    private int _UnitParameter(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke })
        {
            return -1;
        }

        for (var index = 0; index < invoke.Parameters.Length; index++)
        {
            if (SymbolEqualityComparer.Default.Equals(invoke.Parameters[index].Type, UnitOfWorkType))
            {
                return index;
            }
        }

        return -1;
    }
}
