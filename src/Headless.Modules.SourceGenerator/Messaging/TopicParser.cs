// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>
/// Finds the <c>CommittedTopic&lt;T&gt;</c> and <c>SignalTopic&lt;T&gt;</c> fields of the project. A module registers only
/// the topics of its own project: the build of the host asks for the module of every other project that declares one.
/// </summary>
internal static class TopicParser
{
    private const string _CommittedTopicName = "CommittedTopic";
    private const string _SignalTopicName = "SignalTopic";

    /// <summary>
    /// A syntax-only filter: a <c>static readonly</c> field whose type, or whose <see langword="new"/> expression, spells the
    /// topic's name or is one plain name. A plain name may be a <see langword="using"/> alias, also one that another file
    /// declares for the whole project. A topic that is created anywhere else already has an error of its own.
    /// </summary>
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node
            is VariableDeclaratorSyntax
            {
                Initializer.Value: { } value,
                Parent: VariableDeclarationSyntax { Parent: FieldDeclarationSyntax field } declaration
            }
        && _CreationOf(value, declaration.Type) is ({ ArgumentList.Arguments.Count: > 0 }, var created)
        && _MayBeTopic(created)
        && field.Modifiers.Any(SyntaxKind.StaticKeyword)
        && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword);

    public static TopicResult? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var declarator = (VariableDeclaratorSyntax)context.Node;
        var model = context.SemanticModel;
        var fieldType = ((VariableDeclarationSyntax)declarator.Parent!).Type;
        var (creation, created) = _CreationOf(declarator.Initializer!.Value, fieldType)!.Value;

        if (
            model.GetDeclaredSymbol(declarator, cancellationToken) is not IFieldSymbol field
            // The created type, not the field's: a field may be typed as the base Topic<T>. A binding of the creation itself
            // costs more, and most fields that a plain name lets through are no topics.
            || (created == fieldType ? field.Type : SyntaxNames.Bind(model, created))
                is not INamedTypeSymbol { TypeArguments.Length: 1 } topic
            || _FactKind(topic) is not { } kind
            // Code that does not compile yet has its own error.
            || UnresolvedDependency.HasErrorType(topic)
            || field.Type is IErrorTypeSymbol
            || _Argument(creation!, "name", position: 0) is not { } nameArgument
            || SyntaxNames.TextOf(model, nameArgument, cancellationToken) is not { } name
        )
        {
            return null;
        }

        var message = topic.TypeArguments[0];
        var location = declarator.Identifier.GetLocation();
        var diagnostics = new List<DiagnosticInfo>();

        if (_FindObstacle(model.Compilation, field, topic) is { } obstacle)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.UnusableTopic,
                    location,
                    $"{field.ContainingType.Name}.{field.Name}",
                    obstacle
                )
            );
        }

        if (message.IsAbstract || message is { SpecialType: SpecialType.System_Object } or IDynamicTypeSymbol)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.AbstractTopicMessage,
                    location,
                    $"{field.ContainingType.Name}.{field.Name}",
                    message.ToDisplayString()
                )
            );
        }

        var isConsumedElsewhere =
            _Argument(creation!, "consumedElsewhere", position: 1) is { } argument
            && model.GetConstantValue(argument, cancellationToken).Value is true;

        return new TopicResult(
            diagnostics.Count > 0
                ? null
                : new TopicModel(
                    kind,
                    RoleTypeNames.Of(field.ContainingType),
                    field.Name,
                    RoleTypeNames.Of(message),
                    name,
                    isConsumedElsewhere
                ),
            LocationInfo.From(location),
            diagnostics.ToEquatableArray()
        );
    }

    /// <summary>Compares the topics of one project, and keeps one per message type.</summary>
    public static DeclaredTopics Combine(EquatableArray<TopicResult> results)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var byMessage = new Dictionary<string, TopicModel>(StringComparer.Ordinal);

        // Source order is not stable across partial edits, so "the second topic" is the second by location.
        foreach (
            var result in results
                .OrderBy(result => result.Location?.FilePath ?? "", StringComparer.Ordinal)
                .ThenBy(result => result.Location?.TextSpan.Start ?? 0)
        )
        {
            diagnostics.AddRange(result.Diagnostics);

            if (result.Topic is not { } topic)
            {
                continue;
            }

            if (byMessage.TryGetValue(topic.MessageTypeName, out var first))
            {
                diagnostics.Add(
                    new(
                        DiagnosticDescriptors.DuplicateTopic,
                        result.Location,
                        new EquatableArray<string>([
                            _Display(topic.MessageTypeName),
                            _Display($"{first.HolderTypeName}.{first.FieldName}"),
                            _Display($"{topic.HolderTypeName}.{topic.FieldName}"),
                        ])
                    )
                );

                continue;
            }

            byMessage.Add(topic.MessageTypeName, topic);
        }

        return new(
            results.Count > 0,
            byMessage.Values.OrderBy(topic => topic.Expression, StringComparer.Ordinal).ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    /// <summary>
    /// The creation in a field's value and the type it names, which is <paramref name="fieldType"/> when nothing closer says
    /// it.
    /// </summary>
    private static (BaseObjectCreationExpressionSyntax? Creation, TypeSyntax Created)? _CreationOf(
        ExpressionSyntax value,
        TypeSyntax fieldType
    )
    {
        var created = fieldType;

        while (true)
        {
            switch (value)
            {
                case ObjectCreationExpressionSyntax creation:
                    return (creation, creation.Type);
                case ImplicitObjectCreationExpressionSyntax creation:
                    return (creation, created);
                case ParenthesizedExpressionSyntax parenthesized:
                    value = parenthesized.Expression;
                    break;
                case PostfixUnaryExpressionSyntax postfix:
                    value = postfix.Operand;
                    break;
                case CastExpressionSyntax cast:
                    (value, created) = (cast.Expression, cast.Type);
                    break;
                default:
                    return null;
            }
        }
    }

    private static bool _MayBeTopic(TypeSyntax type) =>
        type switch
        {
            GenericNameSyntax name => name.Identifier.ValueText is _CommittedTopicName or _SignalTopicName,
            QualifiedNameSyntax { Right: GenericNameSyntax name } => _MayBeTopic(name),
            AliasQualifiedNameSyntax { Name: GenericNameSyntax name } => _MayBeTopic(name),
            NullableTypeSyntax nullable => _MayBeTopic(nullable.ElementType),
            IdentifierNameSyntax => true,
            _ => false,
        };

    private static string? _FactKind(INamedTypeSymbol topic) =>
        topic.Name switch
        {
            _CommittedTopicName when _IsMessaging(topic) => SourceGeneratorConstants.CommittedTopicFactKind,
            _SignalTopicName when _IsMessaging(topic) => SourceGeneratorConstants.SignalTopicFactKind,
            _ => null,
        };

    private static ExpressionSyntax? _Argument(BaseObjectCreationExpressionSyntax creation, string name, int position)
    {
        if (creation.ArgumentList is not { Arguments: var arguments })
        {
            return null;
        }

        foreach (var argument in arguments)
        {
            if (string.Equals(argument.NameColon?.Name.Identifier.ValueText, name, StringComparison.Ordinal))
            {
                return argument.Expression;
            }
        }

        return arguments.Count > position && arguments[position].NameColon is null
            ? arguments[position].Expression
            : null;
    }

    /// <summary>
    /// Why generated code cannot pass the field to <c>AddTopic</c>, with what to change, or <see langword="null"/>.
    /// </summary>
    private static string? _FindObstacle(Compilation compilation, IFieldSymbol field, INamedTypeSymbol topic)
    {
        for (var holder = field.ContainingType; holder is not null; holder = holder.ContainingType)
        {
            if (holder.IsGenericType || holder.IsFileLocal)
            {
                return $"'{holder.Name}' is {(holder.IsGenericType ? "generic" : "file-local")}; move the field to a class that is neither";
            }
        }

        if (!compilation.IsSymbolAccessibleWithin(field, compilation.Assembly))
        {
            return "the field or a class around it is private or protected; make both internal or public";
        }

        return
            field.Type is INamedTypeSymbol { Name: "Topic" or _CommittedTopicName or _SignalTopicName, Arity: 1 } type
            && _IsMessaging(type)
            ? null
            : $"the field has the type '{field.Type.ToDisplayString()}', which hides the message; make it '{topic.Name}<{topic.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}>'";
    }

    private static bool _IsMessaging(INamedTypeSymbol type) =>
        string.Equals(type.ContainingNamespace.ToDisplayString(), "Headless.Messaging", StringComparison.Ordinal);

    private static string _Display(string name) => name.Replace("global::", string.Empty);
}
