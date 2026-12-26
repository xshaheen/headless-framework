// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Decides whether a call runs only after a block that owned a transaction has committed, in the same function. It
/// walks from the call out to the block, and keeps every condition the path between them depends on. A condition that
/// does not read what the block returned or wrote is no obstacle. One that does must read as success.
/// </summary>
internal sealed class PathAfterBlock(SemanticModel model, UnitOfWorkBlock blocks, CancellationToken cancellationToken)
{
    private readonly List<(ExpressionSyntax Condition, bool Holds)> _conditions = [];

    /// <summary>Statements between the block and the call, which can carry the block's result into another local.</summary>
    private readonly List<StatementSyntax> _between = [];

    public bool Follows(InvocationExpressionSyntax call)
    {
        // The argument of the call runs before the call, as in queue.EnqueueAsync(await factory.RunAsync(...)).
        if (_BlockIn(call.ArgumentList) is not null)
        {
            return true;
        }

        SyntaxNode current = call;

        foreach (var ancestor in call.Ancestors())
        {
            if (
                ControlFlow.IsFunction(ancestor)
                || ControlFlow.IsMember(ancestor)
                || ancestor is CatchClauseSyntax or FinallyClauseSyntax
            )
            {
                return false;
            }

            // The block can sit in the header of a statement whose body holds the call.
            if (_HeaderOf(ancestor, current) is { } header)
            {
                _AddCondition(ancestor, current);

                if (_BlockIn(header) is { } inHeader)
                {
                    return _ReadsAsSuccess(inHeader, ancestor);
                }
            }

            if (_FindAmong(ControlFlow.StatementsOf(ancestor), current) is var (block, statement))
            {
                return _ReadsAsSuccess(block, statement);
            }

            current = ancestor;
        }

        return false;
    }

    /// <summary>Walks back over the statements before the call and stops at the nearest one that ran a block.</summary>
    private (InvocationExpressionSyntax Block, StatementSyntax Statement)? _FindAmong(
        IEnumerable<StatementSyntax>? statements,
        SyntaxNode current
    )
    {
        foreach (
            var statement in (statements ?? [])
                .TakeWhile(candidate => candidate.SpanStart < current.SpanStart)
                .Reverse()
        )
        {
            if (_BlockIn(statement) is { } block)
            {
                // if (!(await factory.RunAsync(...)).IsSuccess) { return; } guards the call as well as holding the block.
                _AddGuard(statement);
                return (block, statement);
            }

            _AddGuard(statement);
            _between.Add(statement);
        }

        return null;
    }

    private InvocationExpressionSyntax? _BlockIn(SyntaxNode node) =>
        ControlFlow.CallsThatRan(node).FirstOrDefault(call => blocks.IsBlock(model, call, cancellationToken));

    /// <summary>What a statement or an expression evaluates before the part of it that holds the call.</summary>
    private static ExpressionSyntax? _HeaderOf(SyntaxNode node, SyntaxNode part) =>
        node switch
        {
            IfStatementSyntax branch when part != branch.Condition => branch.Condition,
            SwitchStatementSyntax @switch when part != @switch.Expression => @switch.Expression,
            SwitchExpressionSyntax @switch when part != @switch.GoverningExpression => @switch.GoverningExpression,
            ConditionalExpressionSyntax conditional when part != conditional.Condition => conditional.Condition,
            CommonForEachStatementSyntax loop when part != loop.Expression => loop.Expression,
            WhileStatementSyntax loop when part != loop.Condition => loop.Condition,
            BinaryExpressionSyntax binary when part == binary.Right => binary.Left,
            _ => null,
        };

    private void _AddCondition(SyntaxNode node, SyntaxNode part)
    {
        switch (node)
        {
            case IfStatementSyntax branch:
                _conditions.Add((branch.Condition, Holds: part == branch.Statement));
                break;
            case ConditionalExpressionSyntax conditional:
                _conditions.Add((conditional.Condition, Holds: part == conditional.WhenTrue));
                break;
            case WhileStatementSyntax loop:
                _conditions.Add((loop.Condition, Holds: true));
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression):
                _conditions.Add((binary.Left, Holds: true));
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                _conditions.Add((binary.Left, Holds: false));
                break;
            // A switch can select a failure as well as a success, so its subject counts as a value nobody can read.
            case SwitchStatementSyntax @switch:
                _conditions.Add((@switch.Expression, Holds: true));
                break;
            case SwitchExpressionSyntax @switch:
                _conditions.Add((@switch.GoverningExpression, Holds: true));
                break;
        }
    }

    /// <summary>A statement that leaves the function on one branch puts the call on the other one.</summary>
    private void _AddGuard(StatementSyntax statement)
    {
        switch (statement)
        {
            case IfStatementSyntax branch when ControlFlow.Exits(branch.Statement):
                _conditions.Add((branch.Condition, Holds: false));
                break;
            case IfStatementSyntax { Else: { } @else } branch when ControlFlow.Exits(@else.Statement):
                _conditions.Add((branch.Condition, Holds: true));
                break;
            case SwitchStatementSyntax @switch
                when @switch
                    .DescendantNodes(node => !ControlFlow.IsFunction(node))
                    .Any(node => node is ReturnStatementSyntax or ThrowStatementSyntax):
                _conditions.Add((@switch.Expression, Holds: true));
                break;
        }
    }

    private bool _ReadsAsSuccess(InvocationExpressionSyntax block, SyntaxNode holder)
    {
        if (_conditions.Count == 0)
        {
            return true;
        }

        var results = _ResultsOf(block, holder);

        return _conditions.TrueForAll(entry =>
            _Read(entry.Condition, entry.Holds, block, results) is Meaning.Success or Meaning.Unrelated
        );
    }

    /// <summary>
    /// Every local that carries what the block returned or wrote: one its statement declares or assigns, one it assigns
    /// from inside, and one a later statement derives from any of those.
    /// </summary>
    private HashSet<ISymbol> _ResultsOf(InvocationExpressionSyntax block, SyntaxNode holder)
    {
        var results = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        // The body of the statement that holds the block, if it has one, is not part of how the result is kept.
        _AddWrittenLocals(holder is IfStatementSyntax branch ? branch.Condition : holder, results);
        _AddWrittenLocals(block, results);

        for (var index = _between.Count - 1; index >= 0; index--)
        {
            if (_Reads(_between[index], results))
            {
                _AddWrittenLocals(_between[index], results);
            }
        }

        foreach (var (condition, _) in _conditions)
        {
            if (_Reads(condition, results))
            {
                _AddWrittenLocals(condition, results);
            }
        }

        return results;
    }

    private void _AddWrittenLocals(SyntaxNode node, HashSet<ISymbol> results)
    {
        foreach (var descendant in node.DescendantNodesAndSelf())
        {
            var symbol = descendant switch
            {
                VariableDeclaratorSyntax or SingleVariableDesignationSyntax => model.GetDeclaredSymbol(
                    descendant,
                    cancellationToken
                ),
                AssignmentExpressionSyntax { Left: IdentifierNameSyntax target } => model
                    .GetSymbolInfo(target, cancellationToken)
                    .Symbol,
                _ => null,
            };

            if (symbol is ILocalSymbol)
            {
                results.Add(symbol);
            }
        }
    }

    private bool _Reads(SyntaxNode node, HashSet<ISymbol> results) =>
        results.Count > 0
        && node.DescendantNodesAndSelf()
            .OfType<IdentifierNameSyntax>()
            .Any(identifier => _IsResult(identifier, results));

    private bool _IsResult(ExpressionSyntax expression, HashSet<ISymbol> results) =>
        expression is IdentifierNameSyntax identifier
        && results.Any(result => string.Equals(result.Name, identifier.Identifier.ValueText, StringComparison.Ordinal))
        && model.GetSymbolInfo(identifier, cancellationToken).Symbol is { } symbol
        && results.Contains(symbol);

    /// <summary>What it says about the block that <paramref name="condition"/> came out as <paramref name="holds"/>.</summary>
    private Meaning _Read(
        ExpressionSyntax condition,
        bool holds,
        InvocationExpressionSyntax block,
        HashSet<ISymbol> results
    )
    {
        switch (condition)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return _Read(parenthesized.Expression, holds, block, results);
            case PrefixUnaryExpressionSyntax negation when negation.IsKind(SyntaxKind.LogicalNotExpression):
                return _Read(negation.Operand, !holds, block, results);
            // Both sides are known when '&&' is true or '||' is false; otherwise either one can be the reason.
            case BinaryExpressionSyntax binary
                when binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression):
                return _Join(
                    _Read(binary.Left, holds, block, results),
                    _Read(binary.Right, holds, block, results),
                    bothKnown: binary.IsKind(SyntaxKind.LogicalAndExpression) == holds
                );
        }

        if (!condition.Span.Contains(block.Span) && !_Reads(condition, results))
        {
            return Meaning.Unrelated;
        }

        return _SaysSuccess(condition, block, results) switch
        {
            null => Meaning.Unknown,
            { } success => success == holds ? Meaning.Success : Meaning.Failure,
        };
    }

    private static Meaning _Join(Meaning left, Meaning right, bool bothKnown)
    {
        if (left == right)
        {
            return left;
        }

        if (!bothKnown || left is Meaning.Unknown || right is Meaning.Unknown)
        {
            return Meaning.Unknown;
        }

        return left is Meaning.Failure || right is Meaning.Failure ? Meaning.Failure : Meaning.Success;
    }

    /// <summary>
    /// Whether a true <paramref name="condition"/> means the block succeeded, from the members of <c>Result</c> and from
    /// a null check, because a block that found nothing returns null. <see langword="null"/> when it could mean either.
    /// </summary>
    private bool? _SaysSuccess(
        ExpressionSyntax condition,
        InvocationExpressionSyntax block,
        HashSet<ISymbol> results
    ) =>
        condition switch
        {
            MemberAccessExpressionSyntax access when _IsOutcome(access.Expression, block, results) => _MeaningOf(
                access.Name
            ),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
                when _IsOutcome(access.Expression, block, results) => _MeaningOf(access.Name),
            IsPatternExpressionSyntax pattern when _IsOutcome(pattern.Expression, block, results) =>
                pattern.Pattern switch
                {
                    ConstantPatternSyntax constant when _IsNull(constant.Expression) => false,
                    UnaryPatternSyntax { Pattern: ConstantPatternSyntax constant } when _IsNull(constant.Expression) =>
                        true,
                    RecursivePatternSyntax { PropertyPatternClause.Subpatterns.Count: 0 } => true,
                    _ => null,
                },
            BinaryExpressionSyntax comparison
                when _IsNull(comparison.Right) && _IsOutcome(comparison.Left, block, results) =>
                comparison.Kind() switch
                {
                    SyntaxKind.EqualsExpression => false,
                    SyntaxKind.NotEqualsExpression => true,
                    _ => null,
                },
            _ => null,
        };

    private bool _IsOutcome(ExpressionSyntax expression, InvocationExpressionSyntax block, HashSet<ISymbol> results) =>
        expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => _IsOutcome(parenthesized.Expression, block, results),
            AwaitExpressionSyntax awaited => _IsOutcome(awaited.Expression, block, results),
            InvocationExpressionSyntax call when call == block => true,
            InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } access,
            } => _IsOutcome(access.Expression, block, results),
            _ => _IsResult(expression, results),
        };

    private static bool? _MeaningOf(SimpleNameSyntax member) =>
        member.Identifier.ValueText switch
        {
            "IsSuccess" or "TryGetValue" => true,
            "IsFailure" or "TryGetError" => false,
            _ => null,
        };

    private static bool _IsNull(ExpressionSyntax expression) => expression.IsKind(SyntaxKind.NullLiteralExpression);

    /// <summary>What the path to the call says about the block.</summary>
    private enum Meaning
    {
        /// <summary>The condition does not read what the block returned or wrote.</summary>
        Unrelated = 0,

        /// <summary>The condition reads the result, and no one can tell which way.</summary>
        Unknown = 1,

        /// <summary>The block succeeded on this path.</summary>
        Success = 2,

        /// <summary>The block failed on this path.</summary>
        Failure = 3,
    }
}
