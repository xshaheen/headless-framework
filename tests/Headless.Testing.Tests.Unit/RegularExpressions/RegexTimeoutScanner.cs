// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tests.RegularExpressions;

/// <summary>Finds each regular expression in a source file that has a match timeout, stated or implied.</summary>
/// <remarks>
/// A match timeout measures wall-clock time, so a busy machine fails short, valid input. An omitted timeout is one too:
/// it takes the process default, <c>REGEX_DEFAULT_MATCH_TIMEOUT</c>. A pattern that needs its timeout says why in a
/// <c>// regex-timeout: reason</c> comment above the statement or member that states it.
/// </remarks>
internal static class RegexTimeoutScanner
{
    private const string _ReasonMarker = "regex-timeout:";

    private static readonly HashSet<string> _StaticMethods =
    [
        with(StringComparer.Ordinal),
        "Count",
        "EnumerateMatches",
        "EnumerateSplits",
        "IsMatch",
        "Match",
        "Matches",
        "Replace",
        "Split",
    ];

    /// <summary>The line of each finding, from 1.</summary>
    public static IReadOnlyList<int> Scan(string source, CancellationToken cancellationToken)
    {
        // Parsing every file of the repository would dominate the scan, and few of them name a pattern.
        if (
            !source.Contains("Regex", StringComparison.Ordinal)
            && !source.Contains("RegularExpression", StringComparison.Ordinal)
            && !source.Contains(".Matches(", StringComparison.Ordinal)
        )
        {
            return [];
        }

        return
        [
            .. CSharpSyntaxTree
                .ParseText(source, cancellationToken: cancellationToken)
                .GetRoot(cancellationToken)
                .DescendantNodes()
                .Where(static node => _HasTimeout(node) && !_StatesReason(node))
                .Select(static node => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1),
        ];
    }

    private static bool _HasTimeout(SyntaxNode node)
    {
        return node switch
        {
            AttributeSyntax attribute => _LastName(attribute.Name) switch
            {
                "GeneratedRegex" or "GeneratedRegexAttribute" => !_IsInfinite(attribute.ArgumentList),
                // It cannot be made infinite: a MatchTimeoutInMilliseconds of -1 takes the process default.
                "RegularExpression" or "RegularExpressionAttribute" => true,
                _ => false,
            },
            ObjectCreationExpressionSyntax creation => string.Equals(
                _LastName(creation.Type),
                "Regex",
                StringComparison.Ordinal
            ) && !_IsInfinite(creation.ArgumentList),
            ImplicitObjectCreationExpressionSyntax creation => _CreatesRegex(creation)
                && !_IsInfinite(creation.ArgumentList),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } call => _IsStaticMatch(
                member
            )
                ? !_IsInfinite(call.ArgumentList)
                : _IsTextRule(member, call.ArgumentList),
            _ => false,
        };
    }

    private static bool _IsInfinite(SyntaxNode? arguments)
    {
        return arguments switch
        {
            ArgumentListSyntax list => list.Arguments.Any(static x => _IsInfiniteValue(x.Expression)),
            AttributeArgumentListSyntax list => list.Arguments.Any(static x => _IsInfiniteValue(x.Expression)),
            _ => false,
        };
    }

    /// <summary>Only the argument itself counts: an infinite value nested in another argument sets no match timeout.</summary>
    private static bool _IsInfiniteValue(ExpressionSyntax expression)
    {
        return expression switch
        {
            ParenthesizedExpressionSyntax x => _IsInfiniteValue(x.Expression),
            ConditionalExpressionSyntax x => _IsInfiniteValue(x.WhenTrue) && _IsInfiniteValue(x.WhenFalse),
            // The left side is a timeout the caller chose to pass.
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } x => _IsInfiniteValue(x.Right),
            MemberAccessExpressionSyntax x => x.ToString() is var text
                && (
                    text.EndsWith("Regex.InfiniteMatchTimeout", StringComparison.Ordinal)
                    || text.EndsWith("Timeout.Infinite", StringComparison.Ordinal)
                    || text.EndsWith("Timeout.InfiniteTimeSpan", StringComparison.Ordinal)
                ),
            _ => false,
        };
    }

    private static bool _IsStaticMatch(MemberAccessExpressionSyntax member)
    {
        return member.Expression is NameSyntax or MemberAccessExpressionSyntax
            && _StaticMethods.Contains(member.Name.Identifier.ValueText)
            && member.Expression.ToString()
                is "Regex"
                    or "System.Text.RegularExpressions.Regex"
                    or "global::System.Text.RegularExpressions.Regex";
    }

    /// <summary>FluentValidation builds the regex of a <c>Matches("pattern")</c> rule itself, with a two-second timeout.</summary>
    private static bool _IsTextRule(MemberAccessExpressionSyntax member, ArgumentListSyntax arguments)
    {
        return string.Equals(member.Name.Identifier.ValueText, "Matches", StringComparison.Ordinal)
            && _IsRuleBuilder(member.Expression)
            && arguments.Arguments.FirstOrDefault()?.Expression
                is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression }
                    or InterpolatedStringExpressionSyntax
                    or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression };
    }

    /// <summary>A rule chain is a call, or the builder parameter of an extension method. <c>regex.Matches("text")</c> is neither.</summary>
    private static bool _IsRuleBuilder(ExpressionSyntax receiver)
    {
        return receiver switch
        {
            InvocationExpressionSyntax => true,
            IdentifierNameSyntax name => name.Ancestors()
                .OfType<BaseMethodDeclarationSyntax>()
                .SelectMany(static x => x.ParameterList.Parameters)
                .Any(x =>
                    string.Equals(x.Identifier.ValueText, name.Identifier.ValueText, StringComparison.Ordinal)
                    && x.Type is not null
                    && _LastName(x.Type)?.StartsWith("IRuleBuilder", StringComparison.Ordinal) == true
                ),
            _ => false,
        };
    }

    /// <summary>A target-typed <c>new(...)</c> names no type, so the options or the declaration around it tell.</summary>
    private static bool _CreatesRegex(ImplicitObjectCreationExpressionSyntax creation)
    {
        if (
            creation
                // The options of a nested pattern belong to that pattern, not to the object that holds it.
                .ArgumentList.DescendantNodes(static x =>
                    x is not (LambdaExpressionSyntax or BaseObjectCreationExpressionSyntax)
                )
                .OfType<IdentifierNameSyntax>()
                .Any(static x => string.Equals(x.Identifier.ValueText, "RegexOptions", StringComparison.Ordinal))
        )
        {
            return true;
        }

        var declared = _TargetType(creation);

        return declared is not null && string.Equals(_LastName(declared), "Regex", StringComparison.Ordinal);
    }

    private static TypeSyntax? _TargetType(ExpressionSyntax expression)
    {
        return expression.Parent switch
        {
            ParenthesizedExpressionSyntax x => _TargetType(x),
            ConditionalExpressionSyntax x => _TargetType(x),
            AssignmentExpressionSyntax { Left: IdentifierNameSyntax or MemberAccessExpressionSyntax } x =>
                _DeclaredType(x.Left) ?? _TargetType(x),
            AssignmentExpressionSyntax x => _TargetType(x),
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax x } } =>
                x.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax x } => x.Type,
            ArrowExpressionClauseSyntax or ReturnStatementSyntax => _ReturnType(expression),
            _ => null,
        };
    }

    /// <summary>The type of the field or property an assignment names, when the same file declares it.</summary>
    private static TypeSyntax? _DeclaredType(ExpressionSyntax target)
    {
        var name = target switch
        {
            IdentifierNameSyntax x => x.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } x => x.Name.Identifier.ValueText,
            _ => null,
        };

        return target
            .Ancestors()
            .OfType<TypeDeclarationSyntax>()
            .FirstOrDefault()
            ?.Members.Select(member =>
                member switch
                {
                    FieldDeclarationSyntax x
                        when x.Declaration.Variables.Any(v =>
                            string.Equals(v.Identifier.ValueText, name, StringComparison.Ordinal)
                        ) => x.Declaration.Type,
                    PropertyDeclarationSyntax x
                        when string.Equals(x.Identifier.ValueText, name, StringComparison.Ordinal) => x.Type,
                    _ => null,
                }
            )
            .FirstOrDefault(static x => x is not null);
    }

    private static TypeSyntax? _ReturnType(SyntaxNode node)
    {
        return node.Ancestors()
            .FirstOrDefault(static x =>
                x is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax
            ) switch
        {
            LocalFunctionStatementSyntax x => x.ReturnType,
            MethodDeclarationSyntax x => x.ReturnType,
            PropertyDeclarationSyntax x => x.Type,
            _ => null,
        };
    }

    private static bool _StatesReason(SyntaxNode node)
    {
        var owner = node.Ancestors().FirstOrDefault(static x => x is StatementSyntax or MemberDeclarationSyntax);

        return owner is not null
            && owner
                .GetLeadingTrivia()
                .Select(static x => x.ToString())
                .Any(static comment =>
                    comment.IndexOf(_ReasonMarker, StringComparison.Ordinal) is >= 0 and var index
                    && comment.AsSpan(index + _ReasonMarker.Length).Trim().Length > 0
                );
    }

    private static string? _LastName(TypeSyntax type)
    {
        return type switch
        {
            NullableTypeSyntax nullable => _LastName(nullable.ElementType),
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax aliased => aliased.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null,
        };
    }
}
