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
        return arguments is not null
            && arguments
                .DescendantNodes()
                .OfType<MemberAccessExpressionSyntax>()
                .Select(static x => x.ToString())
                .Any(static x =>
                    x.EndsWith("Regex.InfiniteMatchTimeout", StringComparison.Ordinal)
                    || x.EndsWith("Timeout.Infinite", StringComparison.Ordinal)
                );
    }

    private static bool _IsStaticMatch(MemberAccessExpressionSyntax member)
    {
        return member.Expression is NameSyntax or MemberAccessExpressionSyntax
            && _StaticMethods.Contains(member.Name.Identifier.ValueText)
            && member.Expression.ToString() is "Regex" or "System.Text.RegularExpressions.Regex";
    }

    /// <summary>FluentValidation builds the regex of a <c>Matches("pattern")</c> rule itself, with a two-second timeout.</summary>
    private static bool _IsTextRule(MemberAccessExpressionSyntax member, ArgumentListSyntax arguments)
    {
        return string.Equals(member.Name.Identifier.ValueText, "Matches", StringComparison.Ordinal)
            && arguments.Arguments.FirstOrDefault()?.Expression
                is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression }
                    or InterpolatedStringExpressionSyntax;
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

        var declared = creation.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax x } } =>
                x.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax x } => x.Type,
            ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax x } => x.Type,
            ArrowExpressionClauseSyntax { Parent: MethodDeclarationSyntax x } => x.ReturnType,
            AssignmentExpressionSyntax
            {
                Parent: ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax x }
            } => x.Type,
            _ => null,
        };

        return declared is not null && string.Equals(_LastName(declared), "Regex", StringComparison.Ordinal);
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
