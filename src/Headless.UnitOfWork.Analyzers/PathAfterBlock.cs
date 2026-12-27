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

    /// <summary>
    /// The variables that hold all the block returned. One that holds a part, such as an error, can say the opposite: not
    /// null means that the block failed.
    /// </summary>
    private readonly HashSet<ISymbol> _whole = [with(SymbolEqualityComparer.Default)];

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
            if (ControlFlow.HeaderOf(ancestor, current) is { } header)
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
                _AddHolder(statement, block);
                return (block, statement);
            }

            _AddGuard(statement);
            _between.Add(statement);
        }

        return null;
    }

    /// <summary>
    /// Keeps the conditions inside the statement that holds the block, as in <c>using (scope) { var result = await
    /// factory.RunAsync(…); if (result.IsSuccess) return; }</c>.
    /// </summary>
    private void _AddHolder(StatementSyntax holder, InvocationExpressionSyntax block)
    {
        // if (!(await factory.RunAsync(...)).IsSuccess) { return; } guards the call as well as holding the block.
        if (holder is IfStatementSyntax or SwitchStatementSyntax)
        {
            _AddGuard(holder);
            return;
        }

        var lists = block.Ancestors().TakeWhile(ancestor => holder.Span.Contains(ancestor.Span)).ToList();

        // Later statements first, the order in which the walk back from the call meets them.
        for (var index = lists.Count - 1; index >= 0; index--)
        {
            if (lists[index] is DoStatementSyntax loop)
            {
                _conditions.Add((loop.Condition, Holds: false));
            }

            foreach (
                var statement in (ControlFlow.StatementsOf(lists[index]) ?? [])
                    .Where(candidate => candidate.SpanStart > block.SpanStart)
                    .Reverse()
            )
            {
                _AddGuard(statement, insideHolder: true);
                _between.Add(statement);
            }
        }
    }

    private InvocationExpressionSyntax? _BlockIn(SyntaxNode node) =>
        ControlFlow.CallsThatRan(node).FirstOrDefault(call => blocks.IsBlock(model, call, cancellationToken));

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
            case ForStatementSyntax { Condition: { } condition }:
                _conditions.Add((condition, Holds: true));
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression):
                _conditions.Add((binary.Left, Holds: true));
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                _conditions.Add((binary.Left, Holds: false));
                break;
            // The right side runs only when the left one is null, which a block that found nothing also returns.
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression):
                _AddUncertain(binary.Left);
                break;
            case AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression):
                _AddUncertain(assignment.Left);
                break;
            case SwitchStatementSyntax or SwitchExpressionSyntax:
                _AddSwitch(node);
                break;
        }
    }

    /// <summary>
    /// A switch can select a failure as well as a success, so its subject and its <c>when</c> clauses count as values
    /// nobody can read.
    /// </summary>
    private void _AddSwitch(SyntaxNode node)
    {
        var (subject, clauses) = node switch
        {
            SwitchStatementSyntax @switch => (
                @switch.Expression,
                @switch
                    .Sections.SelectMany(section => section.Labels)
                    .Select(label => (label as CasePatternSwitchLabelSyntax)?.WhenClause)
            ),
            SwitchExpressionSyntax @switch => (@switch.GoverningExpression, @switch.Arms.Select(arm => arm.WhenClause)),
            _ => throw new ArgumentException("The node is not a switch.", nameof(node)),
        };

        _AddUncertain(subject);

        foreach (var clause in clauses)
        {
            if (clause is not null)
            {
                _AddUncertain(clause.Condition);
            }
        }
    }

    /// <summary>
    /// A statement that leaves on one branch puts the call on the other one, which can leave under a condition of its own,
    /// as in <c>if (closed) return; else if (result.IsSuccess) return;</c>. Inside the statement that holds the block, a
    /// break or a continue can lead to the call as well as away from it, so its condition says nothing certain.
    /// </summary>
    private void _AddGuard(StatementSyntax statement, bool insideHolder = false)
    {
        if (statement is BlockSyntax list)
        {
            foreach (var inner in list.Statements)
            {
                _AddGuard(inner, insideHolder);
            }

            return;
        }

        if (statement is IfStatementSyntax branch)
        {
            if (!ControlFlow.CanLeave(branch))
            {
                return;
            }

            var other = branch.Else?.Statement;
            var leaves = _Leaves(branch.Statement, insideHolder);
            var otherLeaves = other is not null && _Leaves(other, insideHolder);

            if (leaves == otherLeaves)
            {
                _AddUncertain(branch.Condition);
            }
            else
            {
                _conditions.Add((branch.Condition, Holds: otherLeaves));
            }

            if (!leaves)
            {
                _AddGuard(branch.Statement, insideHolder);
            }

            if (other is not null && !otherLeaves)
            {
                _AddGuard(other, insideHolder);
            }

            return;
        }

        foreach (var jump in ControlFlow.JumpsIn(statement))
        {
            foreach (var ancestor in jump.Ancestors().TakeWhile(ancestor => statement.Span.Contains(ancestor.Span)))
            {
                if (ancestor is SwitchStatementSyntax)
                {
                    _AddSwitch(ancestor);
                }
                else if (ControlFlow.HeaderOf(ancestor, jump) is { } condition)
                {
                    _AddUncertain(condition);
                }
            }
        }
    }

    private static bool _Leaves(StatementSyntax statement, bool insideHolder) =>
        ControlFlow.Exits(statement)
        && !(
            insideHolder
            && ControlFlow
                .JumpsIn(statement)
                .Any(jump => jump is BreakStatementSyntax or ContinueStatementSyntax or GotoStatementSyntax)
        );

    /// <summary>Keeps a condition that can have come out either way, which matters only when it reads the result.</summary>
    private void _AddUncertain(ExpressionSyntax condition)
    {
        _conditions.Add((condition, Holds: true));
        _conditions.Add((condition, Holds: false));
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
    /// Every variable that carries what the block returned or wrote: one its statement declares or assigns, one it assigns
    /// from inside, and one a later statement derives from any of those.
    /// </summary>
    private HashSet<ISymbol> _ResultsOf(InvocationExpressionSyntax block, SyntaxNode holder)
    {
        var results = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        // The body of the statement that holds the block, if it has one, is not part of how the result is kept.
        _AddWritten(holder is IfStatementSyntax branch ? branch.Condition : holder, results);
        _AddWritten(block, results);
        _AddWhole(holder, block);

        for (var index = _between.Count - 1; index >= 0; index--)
        {
            if (_Reads(_between[index], results))
            {
                _AddWritten(_between[index], results);
            }
        }

        foreach (var (condition, _) in _conditions)
        {
            if (_Reads(condition, results))
            {
                _AddWritten(condition, results);
            }
        }

        return results;
    }

    private void _AddWhole(SyntaxNode holder, InvocationExpressionSyntax block)
    {
        foreach (var ancestor in block.Ancestors().TakeWhile(ancestor => holder.Span.Contains(ancestor.Span)))
        {
            switch (ancestor)
            {
                case VariableDeclaratorSyntax { Initializer.Value: var value } when _IsOutcome(value, block):
                    _AddVariable(model.GetDeclaredSymbol(ancestor, cancellationToken), _whole);
                    return;
                case AssignmentExpressionSyntax
                {
                    Left: IdentifierNameSyntax or MemberAccessExpressionSyntax
                } assignment when _IsOutcome(assignment.Right, block):
                    _AddTarget(assignment.Left, _whole);
                    return;
            }
        }
    }

    private void _AddWritten(SyntaxNode node, HashSet<ISymbol> results)
    {
        foreach (var descendant in node.DescendantNodesAndSelf())
        {
            switch (descendant)
            {
                case VariableDeclaratorSyntax or SingleVariableDesignationSyntax:
                    _AddVariable(model.GetDeclaredSymbol(descendant, cancellationToken), results);
                    break;
                case AssignmentExpressionSyntax assignment:
                    _AddTarget(assignment.Left, results);
                    break;
                case ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None):
                    _AddTarget(argument.Expression, results);
                    break;
            }
        }
    }

    private void _AddTarget(ExpressionSyntax target, HashSet<ISymbol> results)
    {
        if (target is TupleExpressionSyntax tuple)
        {
            foreach (var element in tuple.Arguments)
            {
                _AddTarget(element.Expression, results);
            }
        }
        else if (target is IdentifierNameSyntax or MemberAccessExpressionSyntax)
        {
            _AddVariable(model.GetSymbolInfo(target, cancellationToken).Symbol, results);
        }
    }

    private static void _AddVariable(ISymbol? symbol, HashSet<ISymbol> results)
    {
        if (symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol)
        {
            results.Add(symbol);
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

        return _SaysSuccess(condition, block) switch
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
    private bool? _SaysSuccess(ExpressionSyntax condition, InvocationExpressionSyntax block) =>
        condition switch
        {
            MemberAccessExpressionSyntax access when _IsOutcome(access.Expression, block) => _MeaningOf(access.Name),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
                when _IsOutcome(access.Expression, block) => _MeaningOf(access.Name),
            IsPatternExpressionSyntax pattern when _IsOutcome(pattern.Expression, block) => _MeaningOf(pattern.Pattern),
            BinaryExpressionSyntax comparison when _IsNull(comparison.Right) && _IsOutcome(comparison.Left, block) =>
                comparison.Kind() switch
                {
                    SyntaxKind.EqualsExpression => false,
                    SyntaxKind.NotEqualsExpression => true,
                    _ => null,
                },
            _ => null,
        };

    /// <summary>Whether the expression is all the block returned: the block itself, or a variable that holds its result.</summary>
    private bool _IsOutcome(ExpressionSyntax expression, InvocationExpressionSyntax block) =>
        expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => _IsOutcome(parenthesized.Expression, block),
            AwaitExpressionSyntax awaited => _IsOutcome(awaited.Expression, block),
            InvocationExpressionSyntax call when call == block => true,
            InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } access,
            } => _IsOutcome(access.Expression, block),
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => _IsResult(member.Name, _whole),
            _ => _IsResult(expression, _whole),
        };

    private static bool? _MeaningOf(SimpleNameSyntax member) =>
        member.Identifier.ValueText switch
        {
            "IsSuccess" or "TryGetValue" => true,
            "IsFailure" or "TryGetError" => false,
            _ => null,
        };

    private static bool? _MeaningOf(PatternSyntax pattern) =>
        pattern switch
        {
            ParenthesizedPatternSyntax parenthesized => _MeaningOf(parenthesized.Pattern),
            UnaryPatternSyntax negation => !_MeaningOf(negation.Pattern),
            ConstantPatternSyntax constant when _IsNull(constant.Expression) => false,
            RecursivePatternSyntax { PropertyPatternClause.Subpatterns.Count: 0 } => true,
            RecursivePatternSyntax { PropertyPatternClause.Subpatterns: { Count: 1 } members }
                when members[0] is { NameColon.Name: var member, Pattern: ConstantPatternSyntax value } =>
                value.Expression.Kind() switch
                {
                    SyntaxKind.TrueLiteralExpression => _MeaningOf(member),
                    SyntaxKind.FalseLiteralExpression => !_MeaningOf(member),
                    _ => null,
                },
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
