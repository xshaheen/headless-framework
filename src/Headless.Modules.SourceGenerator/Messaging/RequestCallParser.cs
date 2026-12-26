// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>
/// Finds <c>IRequestClient.RequestAsync&lt;TRequest, TResponse&gt;</c> and
/// <c>GetReplyAsync&lt;TRequest, TResponse&gt;</c> calls, and reads the responders that referenced assemblies state as
/// module facts.
/// </summary>
internal static class RequestCallParser
{
    /// <summary>
    /// A syntax-only filter: a call of a generic member named <c>RequestAsync</c> or <c>GetReplyAsync</c> with two
    /// type arguments, through <c>client.RequestAsync&lt;…&gt;</c> or <c>client?.RequestAsync&lt;…&gt;</c>. Every call
    /// spells both type arguments, because <c>TResponse</c> appears in no parameter and so cannot be inferred.
    /// </summary>
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is InvocationExpressionSyntax invocation
        && _GenericName(invocation) is { } name
        && name.Identifier.ValueText
            is SourceGeneratorConstants.RequestMethodName
                or SourceGeneratorConstants.GetReplyMethodName
        && name.TypeArgumentList.Arguments.Count == 2;

    public static RequestCallModel? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (
            context.SemanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol
                is not IMethodSymbol { TypeArguments.Length: 2 } method
            || !string.Equals(
                method.ContainingType?.OriginalDefinition.ToDisplayString(),
                SourceGeneratorConstants.RequestClientMetadataName,
                StringComparison.Ordinal
            )
        )
        {
            return null;
        }

        // A generic helper passes its own type parameters through, so only a call with concrete types names a pair.
        var request = method.TypeArguments[0];
        var response = method.TypeArguments[1];
        if (!_IsConcrete(request) || !_IsConcrete(response))
        {
            return null;
        }

        return new RequestCallModel(
            _Name(request),
            _Name(response),
            LocationInfo.From(_GenericName(invocation)!.GetLocation())
        );
    }

    /// <summary>
    /// Reads the responders that referenced assemblies state as module facts, as distinct pairs in ordinal order.
    /// </summary>
    /// <remarks>
    /// The facts exist because scanning every class of every reference for <c>IRespond</c> on each edit would be too slow.
    /// Each states the closed interface, because the class may take it from a base type this project does not reference.
    /// </remarks>
    public static EquatableArray<ResponderModel> GetReferencedResponders(
        Compilation compilation,
        CancellationToken cancellationToken
    )
    {
        var definition = compilation.GetTypeByMetadataName(SourceGeneratorConstants.RespondInterfaceMetadataName);
        if (definition is null)
        {
            return EquatableArray<ResponderModel>.Empty;
        }

        var responders = new HashSet<ResponderModel>();
        foreach (var reference in compilation.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
            {
                continue;
            }

            var answered = ModuleFactReader
                .RelatedTypesOf(assembly, SourceGeneratorConstants.ResponderFactKind)
                .Where(type => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, definition));

            responders.UnionWith(
                answered.Select(type => new ResponderModel(_Name(type.TypeArguments[0]), _Name(type.TypeArguments[1])))
            );
        }

        return responders
            .OrderBy(responder => responder.RequestTypeName, StringComparer.Ordinal)
            .ThenBy(responder => responder.ResponseTypeName, StringComparer.Ordinal)
            .ToEquatableArray();
    }

    private static GenericNameSyntax? _GenericName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax name } => name,
            MemberBindingExpressionSyntax { Name: GenericNameSyntax name } => name,
            _ => null,
        };

    private static bool _IsConcrete(ITypeSymbol type) =>
        type switch
        {
            ITypeParameterSymbol => false,
            IArrayTypeSymbol array => _IsConcrete(array.ElementType),
            INamedTypeSymbol named => named.TypeKind != TypeKind.Error && named.TypeArguments.All(_IsConcrete),
            _ => false,
        };

    private static string _Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}
