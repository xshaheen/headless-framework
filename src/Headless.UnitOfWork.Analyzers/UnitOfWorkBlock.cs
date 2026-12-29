// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Recognizes a block that owns a transaction: a call such as <c>factory.RunAsync(db, async (unit, ct) =&gt; …)</c>.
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
        && method.Parameters.Any(parameter => _UnitParameter(parameter.Type) >= 0);

    /// <summary>
    /// The unit that <paramref name="function"/> receives when it is the body of a block that owns a transaction;
    /// otherwise <see langword="null"/>.
    /// </summary>
    public IParameterSymbol? UnitOf(
        SemanticModel model,
        AnonymousFunctionExpressionSyntax function,
        CancellationToken cancellationToken
    )
    {
        if (
            TargetOf(function) is not ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
            || model.GetTypeInfo(function, cancellationToken).ConvertedType is not { } delegateType
            || _UnitParameter(delegateType) is not (>= 0 and var index)
            || model.GetSymbolInfo(call, cancellationToken).Symbol is not IMethodSymbol method
            || !_OwnsTransaction(method)
            || model.GetSymbolInfo(function, cancellationToken).Symbol is not IMethodSymbol lambda
        )
        {
            return null;
        }

        return index < lambda.Parameters.Length ? lambda.Parameters[index] : null;
    }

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
