// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// The questions about execution order the rules need answered, decided from syntax alone. A control-flow graph would
/// answer them too, but it costs a pass over the whole method for every call a rule looks at.
/// </summary>
internal static class ControlFlow
{
    /// <summary>Whether the node is a function of its own, whose body runs at another time than the code around it.</summary>
    public static bool IsFunction(SyntaxNode node) =>
        node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;

    /// <summary>Whether the node ends a method body, so no statement outside it runs in the same call.</summary>
    public static bool IsMember(SyntaxNode node) => node is MemberDeclarationSyntax and not GlobalStatementSyntax;

    /// <summary>The statements of a block, a switch section, or a file of top-level statements; otherwise <see langword="null"/>.</summary>
    public static IEnumerable<StatementSyntax>? StatementsOf(SyntaxNode node) =>
        node switch
        {
            BlockSyntax block => block.Statements,
            SwitchSectionSyntax section => section.Statements,
            // Top-level statements are global statements of the file, not a block.
            CompilationUnitSyntax root => root
                .Members.OfType<GlobalStatementSyntax>()
                .Select(global => global.Statement),
            _ => null,
        };

    /// <summary>Whether code after <paramref name="statement"/> in the same block never runs.</summary>
    public static bool Exits(StatementSyntax statement) =>
        statement switch
        {
            ReturnStatementSyntax or ThrowStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
            GotoStatementSyntax => true,
            YieldStatementSyntax yield => yield.IsKind(SyntaxKind.YieldBreakStatement),
            BlockSyntax block => block.Statements.Any(Exits),
            IfStatementSyntax { Else: { } @else } branch => Exits(branch.Statement) && Exits(@else.Statement),
            UsingStatementSyntax @using => Exits(@using.Statement),
            LockStatementSyntax @lock => Exits(@lock.Statement),
            _ => false,
        };

    /// <summary>What a statement or an expression evaluates before the part of it that holds the call.</summary>
    public static ExpressionSyntax? HeaderOf(SyntaxNode node, SyntaxNode part) =>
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

    /// <summary>
    /// Whether a statement inside <paramref name="node"/>, or <paramref name="node"/> itself, can leave it early. A nested
    /// function leaves only itself.
    /// </summary>
    public static bool CanLeave(SyntaxNode node) => JumpsIn(node).Any();

    /// <summary>
    /// The statements inside <paramref name="node"/> that skip what follows it: a return, a throw, a goto, and a break or a
    /// continue whose loop or switch is not inside <paramref name="node"/>.
    /// </summary>
    public static IEnumerable<StatementSyntax> JumpsIn(SyntaxNode node) =>
        node.DescendantNodesAndSelf(inner => !IsFunction(inner))
            .OfType<StatementSyntax>()
            .Where(statement =>
                statement switch
                {
                    ReturnStatementSyntax or ThrowStatementSyntax or GotoStatementSyntax => true,
                    YieldStatementSyntax => statement.IsKind(SyntaxKind.YieldBreakStatement),
                    BreakStatementSyntax => !_IsCaught(statement, node, bySwitch: true),
                    ContinueStatementSyntax => !_IsCaught(statement, node, bySwitch: false),
                    _ => false,
                }
            );

    private static bool _IsCaught(StatementSyntax jump, SyntaxNode node, bool bySwitch) =>
        jump.Ancestors()
            .TakeWhile(ancestor => node.Span.Contains(ancestor.Span))
            .Any(ancestor =>
                ancestor
                    is WhileStatementSyntax
                        or DoStatementSyntax
                        or ForStatementSyntax
                        or CommonForEachStatementSyntax
                || (bySwitch && ancestor is SwitchStatementSyntax)
            );

    /// <summary>
    /// Every call inside <paramref name="node"/> that has run once <paramref name="node"/> has. A call in a branch, in a
    /// loop body, in the unevaluated side of an operator, or in a nested function is left out.
    /// </summary>
    public static IEnumerable<InvocationExpressionSyntax> CallsThatRan(SyntaxNode node)
    {
        if (node is InvocationExpressionSyntax call)
        {
            yield return call;
        }

        foreach (var child in _ChildrenThatRan(node))
        {
            foreach (var nested in CallsThatRan(child))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<SyntaxNode> _ChildrenThatRan(SyntaxNode node) =>
        node switch
        {
            AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax => [],
            IfStatementSyntax branch => [branch.Condition],
            WhileStatementSyntax loop => [loop.Condition],
            ForStatementSyntax loop =>
            [
                .. loop.Declaration is null ? Enumerable.Empty<SyntaxNode>() : [loop.Declaration],
                .. loop.Initializers,
            ],
            CommonForEachStatementSyntax loop => [loop.Expression],
            SwitchStatementSyntax @switch => [@switch.Expression],
            // A catch that carries on can hide that the try block never finished.
            TryStatementSyntax attempt =>
            [
                .. attempt.Catches.All(handler => Exits(handler.Block)) ? new SyntaxNode[] { attempt.Block } : [],
                .. attempt.Finally is null ? Enumerable.Empty<SyntaxNode>() : [attempt.Finally.Block],
            ],
            ConditionalExpressionSyntax conditional => [conditional.Condition],
            SwitchExpressionSyntax @switch => [@switch.GoverningExpression],
            ConditionalAccessExpressionSyntax access => [access.Expression],
            BinaryExpressionSyntax binary
                when binary.Kind()
                    is SyntaxKind.LogicalAndExpression
                        or SyntaxKind.LogicalOrExpression
                        or SyntaxKind.CoalesceExpression => [binary.Left],
            AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression) =>
            [
                assignment.Left,
            ],
            _ => node.ChildNodes(),
        };
}
