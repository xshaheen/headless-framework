// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator;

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

    /// <summary>The last part of a name, such as <c>AppModule</c> for <c>Orders.AppModule</c>.</summary>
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
    public static ITypeSymbol? Bind(SemanticModel model, TypeSyntax type)
    {
        var body = type.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.OpenBraceToken ?? default;
        var position = body.Span.IsEmpty || body.SpanStart > type.SpanStart ? type.SpanStart : body.Span.End;

        return model.GetSpeculativeTypeInfo(position, type, SpeculativeBindingOption.BindAsTypeOrNamespace).Type;
    }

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
}
