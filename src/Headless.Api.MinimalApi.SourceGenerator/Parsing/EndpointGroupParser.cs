// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.MinimalApi.SourceGenerator.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Api.MinimalApi.SourceGenerator.Parsing;

/// <summary>Finds the types that implement <c>Headless.Api.IEndpointGroup</c>.</summary>
internal static class EndpointGroupParser
{
    /// <summary>
    /// A syntax-only filter: a type whose base list has the simple name <c>IEndpointGroup</c>, qualified or not. It
    /// keeps the semantic model away from every other type with a base list.
    /// </summary>
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is TypeDeclarationSyntax { BaseList: { } baseList } && baseList.Types.Any(_NamesEndpointGroup);

    public static EndpointGroupModel? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;
        if (
            context.SemanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol type
            || !type.AllInterfaces.Any(_IsEndpointGroup)
        )
        {
            return null;
        }

        return new EndpointGroupModel(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            EndpointGroupValidator.Validate(type, declaration.Identifier.GetLocation())
        );
    }

    private static bool _NamesEndpointGroup(BaseTypeSyntax baseType)
    {
        var name = baseType.Type switch
        {
            QualifiedNameSyntax qualified => qualified.Right,
            AliasQualifiedNameSyntax aliased => aliased.Name,
            var type => type as SimpleNameSyntax,
        };

        return string.Equals(
            name?.Identifier.ValueText,
            SourceGeneratorConstants.EndpointGroupInterfaceName,
            StringComparison.Ordinal
        );
    }

    private static bool _IsEndpointGroup(INamedTypeSymbol type) =>
        type is { Name: SourceGeneratorConstants.EndpointGroupInterfaceName, Arity: 0, ContainingType: null }
        && string.Equals(
            type.ContainingNamespace.ToDisplayString(),
            SourceGeneratorConstants.EndpointGroupNamespace,
            StringComparison.Ordinal
        );
}
