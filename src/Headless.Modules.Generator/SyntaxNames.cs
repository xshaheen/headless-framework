// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator;

/// <summary>Reads the names in a call, for the scans that look for one by its name.</summary>
internal static class SyntaxNames
{
    /// <summary>The name of the method that <paramref name="call"/> calls.</summary>
    public static SimpleNameSyntax? MethodOf(InvocationExpressionSyntax call) =>
        call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            SimpleNameSyntax name => name,
            MemberBindingExpressionSyntax binding => binding.Name,
            _ => null,
        };

    /// <summary>The last part of a name, such as <c>OrdersModule</c> for <c>Orders.OrdersModule</c>.</summary>
    public static string? LastPartOf(ExpressionSyntax expression) =>
        (
            expression switch
            {
                MemberAccessExpressionSyntax access => access.Name,
                QualifiedNameSyntax qualified => qualified.Right,
                AliasQualifiedNameSyntax alias => alias.Name,
                _ => expression as SimpleNameSyntax,
            }
        )
            ?.Identifier
            .ValueText;

    /// <summary>
    /// The type that <paramref name="type"/> names, as the type declaration around it sees the name. A type parameter of
    /// the method around it does not resolve.
    /// </summary>
    /// <remarks>
    /// It binds the name alone. <c>GetTypeInfo</c>, or a position inside a factory, would bind the method or the lambda
    /// first, for every call.
    /// </remarks>
    public static ITypeSymbol? Bind(SemanticModel model, TypeSyntax type) =>
        model.GetSpeculativeTypeInfo(_PositionOf(type), type, SpeculativeBindingOption.BindAsTypeOrNamespace).Type;

    /// <summary>
    /// The type that <paramref name="type"/> names, as <see cref="Bind"/> finds it, or <see langword="null"/> when the code
    /// cannot use the name here. <see cref="Bind"/> then answers with the nearest type, such as <c>Page&lt;T&gt;</c> for
    /// <c>Page</c>, or one that is private.
    /// </summary>
    public static ITypeSymbol? BindUsable(SemanticModel model, TypeSyntax type) =>
        model.GetSpeculativeSymbolInfo(_PositionOf(type), type, SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol
        as ITypeSymbol;

    /// <summary>
    /// The constant text of <paramref name="expression"/>, or <see langword="null"/>. Most names are literals, and a literal
    /// needs no binding of the declaration around it.
    /// </summary>
    public static string? TextOf(
        SemanticModel model,
        ExpressionSyntax expression,
        CancellationToken cancellationToken
    ) =>
        expression.IsKind(SyntaxKind.StringLiteralExpression)
            ? ((LiteralExpressionSyntax)expression).Token.ValueText
            : model.GetConstantValue(expression, cancellationToken).Value as string;

    /// <summary>Whether <paramref name="expression"/> is the constant <see langword="true"/>.</summary>
    public static bool IsTrue(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellationToken) =>
        expression.IsKind(SyntaxKind.TrueLiteralExpression)
        || (
            !expression.IsKind(SyntaxKind.FalseLiteralExpression)
            && model.GetConstantValue(expression, cancellationToken).Value is true
        );

    private static int _PositionOf(TypeSyntax type)
    {
        var body = type.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.OpenBraceToken ?? default;

        return body.Span.IsEmpty || body.SpanStart > type.SpanStart ? type.SpanStart : body.Span.End;
    }
}
