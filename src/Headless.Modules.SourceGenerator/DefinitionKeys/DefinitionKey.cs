// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.DefinitionProviders;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.DefinitionKeys;

/// <summary>One permission, setting, or feature key that the project declares.</summary>
/// <param name="Family">What the key names.</param>
/// <param name="Member">The static member that holds the key, with its namespace and type, as a message shows it.</param>
/// <param name="Name">The name the key is defined under.</param>
/// <param name="TypeName">
/// The class around the member that generated code can name, which is a containing one for a key in a private class.
/// <see langword="null"/> when it can name none, as in a <c>file</c> class.
/// </param>
internal sealed record DefinitionKey(DefinitionFamily Family, string Member, string Name, string? TypeName)
{
    private const string _NameParameter = "name";

    /// <summary>
    /// Whether <paramref name="node"/> creates the value of a static member. A key made anywhere else, such as in
    /// <c>FromRuntimeName</c>, is no declaration.
    /// </summary>
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } creation
        && _FindDeclaration(creation) is not null;

    /// <summary>
    /// Reads the name from the constant and not from the member, so that a private key works and no static constructor
    /// runs. A name that is no constant has a rule of its own, <c>HF3006</c>.
    /// </summary>
    /// <remarks>
    /// The type of the member says what the key is, and most names are literals, so most keys need no analysis of the
    /// creation. In a project with a thousand keys that analysis took longer than the rest of the generator.
    /// </remarks>
    public static DefinitionKey? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var creation = (BaseObjectCreationExpressionSyntax)context.Node;
        var model = context.SemanticModel;
        var declaration = _FindDeclaration(creation)!;
        var member = declaration is AssignmentExpressionSyntax assignment
            ? model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol
            : model.GetDeclaredSymbol(declaration, cancellationToken);
        var type = member switch
        {
            IFieldSymbol field => field.Type,
            IPropertySymbol property => property.Type,
            _ => null,
        };

        return
            type is not null
            && _FamilyOf(type) is { } family
            && _IsOwn(member!, declaration, model, cancellationToken)
            && _FindName(creation) is { } argument
            && _ReadText(argument, model, cancellationToken) is { } name
            && !string.IsNullOrWhiteSpace(name)
            ? new DefinitionKey(
                family,
                $"{member!.ContainingType.ToDisplayString()}.{member.Name}",
                name,
                _FindNameableType(member.ContainingType)
            )
            : null;
    }

    // A static constructor can also set a member of an object, or of another type.
    private static bool _IsOwn(
        ISymbol member,
        SyntaxNode declaration,
        SemanticModel model,
        CancellationToken cancellationToken
    ) =>
        member.IsStatic
        && (
            declaration is not AssignmentExpressionSyntax
            || SymbolEqualityComparer.Default.Equals(
                member.ContainingType,
                model.GetEnclosingSymbol(declaration.SpanStart, cancellationToken)?.ContainingType
            )
        );

    private static string? _FindNameableType(INamedTypeSymbol? type)
    {
        while (type is not null && !GeneratedCodeAccessibility.IsDeclarationAccessible(type))
        {
            type = type.ContainingType;
        }

        return type is null ? null : RoleTypeNames.Of(type.IsGenericType ? type.ConstructUnboundGenericType() : type);
    }

    private static string? _ReadText(
        ExpressionSyntax expression,
        SemanticModel model,
        CancellationToken cancellationToken
    ) =>
        expression.IsKind(SyntaxKind.StringLiteralExpression)
            ? ((LiteralExpressionSyntax)expression).Token.ValueText
            : model.GetConstantValue(expression, cancellationToken).Value as string;

    private static ExpressionSyntax? _FindName(BaseObjectCreationExpressionSyntax creation)
    {
        var arguments = creation.ArgumentList!.Arguments;
        var named = arguments.FirstOrDefault(static argument =>
            argument.NameColon?.Name.Identifier.ValueText is _NameParameter
        );

        return (named ?? (arguments[0].NameColon is null ? arguments[0] : null))?.Expression;
    }

    private static DefinitionFamily? _FamilyOf(ITypeSymbol type)
    {
        DefinitionFamily? family = type.MetadataName switch
        {
            "Permission" => DefinitionFamily.Permission,
            // A member may have the type that every setting or feature shares.
            "Setting" or "Setting`1" => DefinitionFamily.Setting,
            "Feature" or "Feature`1" => DefinitionFamily.Feature,
            _ => null,
        };

        return
            family is { } found
            && string.Equals(type.ContainingNamespace?.ToDisplayString(), found.Namespace, StringComparison.Ordinal)
            ? found
            : null;
    }

    /// <summary>The field, the property, or the assignment in a static constructor that takes the key.</summary>
    private static SyntaxNode? _FindDeclaration(ExpressionSyntax creation)
    {
        var value = (SyntaxNode)creation;

        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or PostfixUnaryExpressionSyntax)
        {
            value = value.Parent;
        }

        return value.Parent switch
        {
            EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field }
            } initializer when _IsStatic(field) => initializer.Parent,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } when _IsStatic(property) => property,
            ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax property } when _IsStatic(property) =>
                property,
            AssignmentExpressionSyntax assignment
                when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && assignment.Right == value
                    && assignment.Parent is not InitializerExpressionSyntax
                    && _FindFunction(assignment) is ConstructorDeclarationSyntax constructor
                    && _IsStatic(constructor) => assignment,
            _ => null,
        };
    }

    // A lambda or a local function in the constructor may never run, or run many times.
    private static SyntaxNode? _FindFunction(SyntaxNode node) =>
        node.Ancestors()
            .FirstOrDefault(static ancestor =>
                ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax
            );

    private static bool _IsStatic(MemberDeclarationSyntax member) => member.Modifiers.Any(SyntaxKind.StaticKeyword);
}
