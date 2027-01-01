// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Analyzers;

/// <summary>
/// Finds the unit of work in scope at a call: an <c>IUnitOfWork</c> local or parameter the call can see and still
/// write through, or a block around the call that takes no unit. Scope is lexical because there is no ambient current unit; the explicit handle is the unit's only
/// identity.
/// </summary>
internal static class UnitScope
{
    private static readonly HashSet<string> _CompletionMembers =
    [
        with(StringComparer.Ordinal),
        "CompleteAsync",
        "RollbackAsync",
        "Dispose",
        "DisposeAsync",
    ];

    private static readonly HashSet<string> _CallbackMembers =
    [
        with(StringComparer.Ordinal),
        "OnCompleted",
        "OnFailed",
    ];

    private const string _RequiredUnitMember = "GetRequiredUnitOfWork";
    private const string _ContextUnitMember = "UnitOfWork";

    /// <summary>The contexts that carry a consumer's unit. Each has the two members named above.</summary>
    private static readonly HashSet<string> _ConsumerContexts =
    [
        with(StringComparer.Ordinal),
        "Headless.Messaging.ConsumeContext",
        "Headless.Messaging.ConsumeBatchContext",
    ];

    /// <summary>Returns the innermost eligible unit at <paramref name="call"/>, or <see langword="null"/> when none is.</summary>
    public static UnitInScope? Find(
        SemanticModel model,
        InvocationExpressionSyntax call,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        var position = call.SpanStart;
        UnitInScope? chosen = null;
        var chosenPosition = -1;

        foreach (var symbol in model.LookupSymbols(position))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_Declaration(symbol, unitOfWorkType, cancellationToken) is not { } declaration)
            {
                continue;
            }

            if (declaration.SpanStart <= chosenPosition)
            {
                continue;
            }

            var text = IsUnitOfWork(_TypeOf(symbol)!, unitOfWorkType)
                ? _HeldUnit(model, call, symbol, declaration, unitOfWorkType, cancellationToken)
                : _ConsumerUnit(model, call, symbol, declaration, unitOfWorkType, cancellationToken);

            if (text is not null)
            {
                chosen = new UnitInScope(text);
                chosenPosition = declaration.SpanStart;
            }
        }

        return chosen ?? _UnnamedUnit(model, call, unitOfWorkType, cancellationToken);
    }

    /// <summary>The unit of the innermost block around the call that takes none, under the name a block usually gives it.</summary>
    private static UnitInScope? _UnnamedUnit(
        SemanticModel model,
        InvocationExpressionSyntax call,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        if (UnitOfWorkBlock.Find(model.Compilation) is not { } blocks)
        {
            return null;
        }

        foreach (var ancestor in call.Ancestors().TakeWhile(node => !ControlFlow.IsMember(node)))
        {
            if (!ControlFlow.IsFunction(ancestor))
            {
                continue;
            }

            if (
                ancestor is AnonymousFunctionExpressionSyntax lambda
                && blocks.IsBody(model, lambda, out var unit, cancellationToken)
            )
            {
                // A block that takes a unit was already judged by that unit.
                return unit is null ? new UnitInScope("unit", IsNamed: false) : null;
            }

            if (IsCompletionCallback(model, ancestor, unitOfWorkType, cancellationToken))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a statement that runs on every path to <paramref name="call"/> has already completed, rolled back, or
    /// disposed <paramref name="unit"/>.
    /// </summary>
    public static bool IsEndedBefore(
        SemanticModel model,
        InvocationExpressionSyntax call,
        ISymbol unit,
        CancellationToken cancellationToken
    ) => _EndedBefore(call, expression => _IsReferenceTo(model, expression, unit, cancellationToken));

    /// <summary>Whether <paramref name="type"/> is <c>IUnitOfWork</c>, whatever its nullable annotation.</summary>
    public static bool IsUnitOfWork(ITypeSymbol type, INamedTypeSymbol unitOfWorkType) =>
        SymbolEqualityComparer.Default.Equals(
            type.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
            unitOfWorkType
        );

    private static bool _IsConsumerContext(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (_ConsumerContexts.Contains(current.ToDisplayString()))
            {
                return true;
            }
        }

        return false;
    }

    private static ITypeSymbol? _TypeOf(ISymbol symbol) =>
        symbol switch
        {
            ILocalSymbol local => local.Type,
            // An out parameter is unassigned on entry, and a primary-constructor parameter is type state, like a field.
            IParameterSymbol { RefKind: not RefKind.Out } parameter when !_IsPrimaryConstructorParameter(parameter) =>
                parameter.Type,
            _ => null,
        };

    /// <summary>
    /// The declaration of a local or parameter that holds a unit of work, or of a parameter that holds a consumer's
    /// context; <see langword="null"/> for any other symbol.
    /// </summary>
    private static SyntaxNode? _Declaration(
        ISymbol symbol,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        var holdsUnit =
            _TypeOf(symbol) is { } type
            && (IsUnitOfWork(type, unitOfWorkType) || (symbol is IParameterSymbol && _IsConsumerContext(type)));

        return holdsUnit ? symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) : null;
    }

    /// <summary>The name of a local or parameter whose unit the call can still write through.</summary>
    private static string? _HeldUnit(
        SemanticModel model,
        InvocationExpressionSyntax call,
        ISymbol unit,
        SyntaxNode declaration,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        // LookupSymbols returns every local of the enclosing block, including one declared after the call.
        if (unit is ILocalSymbol && declaration.Span.End > call.SpanStart)
        {
            return null;
        }

        // The syntactic checks run before data-flow analysis, which costs more.
        if (
            _CrossesBoundary(model, call, declaration, unitOfWorkType, cancellationToken)
            || _IsMock(model, declaration, cancellationToken)
            || IsEndedBefore(model, call, unit, cancellationToken)
            || (unit is ILocalSymbol && !_IsDefinitelyAssigned(model, call, declaration, unit))
        )
        {
            return null;
        }

        var unitText = FormatIdentifier(unit.Name);

        // None means nullable analysis is off at the call and cannot tell, so the unit counts.
        return _FlowState(model, call, unitText) is NullableFlowState.NotNull or NullableFlowState.None
            ? unitText
            : null;
    }

    /// <summary>Whether a mocking library made the unit, as in <c>var unit = Substitute.For&lt;IUnitOfWork&gt;()</c>.</summary>
    private static bool _IsMock(SemanticModel model, SyntaxNode declaration, CancellationToken cancellationToken) =>
        declaration is VariableDeclaratorSyntax { Initializer.Value: { } value }
        && Mocks.Declares(model.GetSymbolInfo(value, cancellationToken).Symbol);

    /// <summary>
    /// The expression that reads a consumer's unit from its context, when the code proves the delivery has one. The
    /// consumer's type cannot prove it: the host's inbox guarantee, the storage, and every-instance delivery decide
    /// whether a delivery opens a unit. The code proves it where it has checked <c>context.UnitOfWork</c> for null, or
    /// where it calls <c>context.GetRequiredUnitOfWork()</c>, which throws without one.
    /// </summary>
    private static string? _ConsumerUnit(
        SemanticModel model,
        InvocationExpressionSyntax call,
        ISymbol context,
        SyntaxNode declaration,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        // The consumer can end its unit through any name it gave it, so ending any unit counts.
        if (
            _CrossesBoundary(model, call, declaration, unitOfWorkType, cancellationToken)
            || _EndedBefore(call, expression =>
                model.GetTypeInfo(expression, cancellationToken).Type is { } type && IsUnitOfWork(type, unitOfWorkType)
            )
        )
        {
            return null;
        }

        var contextText = FormatIdentifier(context.Name);
        var property = contextText + "." + _ContextUnitMember;

        // Unlike a held unit, a context is no proof by itself, so a flow state that cannot tell does not count.
        if (_FlowState(model, call, property) is NullableFlowState.NotNull)
        {
            return property;
        }

        return _RequiresUnit(model, call, context, cancellationToken)
            ? contextText + "." + _RequiredUnitMember + "()"
            : null;
    }

    private static NullableFlowState _FlowState(SemanticModel model, SyntaxNode position, string expression) =>
        model
            .GetSpeculativeTypeInfo(
                position.SpanStart,
                SyntaxFactory.ParseExpression(expression),
                SpeculativeBindingOption.BindAsExpression
            )
            .Nullability.FlowState;

    /// <summary>
    /// Whether the method asks <paramref name="context"/> for its required unit on every path through the call: in a
    /// statement that always runs before the call, or in one that always runs after it.
    /// </summary>
    private static bool _RequiresUnit(
        SemanticModel model,
        InvocationExpressionSyntax call,
        ISymbol context,
        CancellationToken cancellationToken
    )
    {
        // A local function can be called from anywhere, so the statements around it prove nothing about its body.
        foreach (var node in ControlFlow.RunsWith(call, static node => node is LocalFunctionStatementSyntax))
        {
            // A branch that depends on the unit can be the one without a unit. Flow analysis has already said so.
            if (node is ExpressionSyntax header && _Reads(header, context, _ContextUnitMember))
            {
                return false;
            }

            if (Asks(node))
            {
                return true;
            }
        }

        return false;

        bool Asks(SyntaxNode node) =>
            ControlFlow
                .CallsThatRan(node)
                .Any(candidate =>
                    candidate.Expression
                        is MemberAccessExpressionSyntax { Name.Identifier.ValueText: _RequiredUnitMember } access
                    && _IsReferenceTo(model, access.Expression, context, cancellationToken)
                );
    }

    internal static string FormatIdentifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
        || SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.AwaitKeyword
            ? "@" + name
            : name;

    private static bool _Reads(ExpressionSyntax expression, ISymbol context, string member) =>
        expression
            .DescendantNodesAndSelf()
            .OfType<MemberAccessExpressionSyntax>()
            .Any(access =>
                string.Equals(access.Name.Identifier.ValueText, member, StringComparison.Ordinal)
                && access.Expression is IdentifierNameSyntax identifier
                && string.Equals(identifier.Identifier.ValueText, context.Name, StringComparison.Ordinal)
            );

    /// <summary>
    /// Whether a function between the call and the unit's declaration hides the unit: a static lambda or local function
    /// cannot capture it, and a callback passed to <c>OnCompleted</c> or <c>OnFailed</c> runs after the transaction has
    /// ended, where the enlisted receiver refuses the write.
    /// </summary>
    private static bool _CrossesBoundary(
        SemanticModel model,
        InvocationExpressionSyntax call,
        SyntaxNode declaration,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        foreach (var ancestor in call.Ancestors())
        {
            if (ancestor is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            {
                continue;
            }

            if (ancestor.Span.Contains(declaration.Span))
            {
                return false;
            }

            if (_IsStatic(ancestor) || IsCompletionCallback(model, ancestor, unitOfWorkType, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsStatic(SyntaxNode function) =>
        function switch
        {
            AnonymousFunctionExpressionSyntax lambda => lambda.Modifiers.Any(SyntaxKind.StaticKeyword),
            LocalFunctionStatementSyntax local => local.Modifiers.Any(SyntaxKind.StaticKeyword),
            _ => false,
        };

    public static bool IsCompletionCallback(
        SemanticModel model,
        SyntaxNode function,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        if (function is AnonymousFunctionExpressionSyntax)
        {
            var target = UnitOfWorkBlock.TargetOf(function);

            if (target is ArgumentSyntax argument)
            {
                return IsCallbackRegistration(model, argument, unitOfWorkType, cancellationToken);
            }

            // A lambda stored in a local first, as in var notify = async () => ...; unit.OnCompleted(notify), is a
            // callback when that local is what gets registered.
            return target is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                && model.GetDeclaredSymbol(declarator, cancellationToken) is ILocalSymbol delegateLocal
                && _IsRegisteredByName(
                    model,
                    declarator,
                    declarator.Identifier.ValueText,
                    delegateLocal,
                    unitOfWorkType,
                    cancellationToken
                );
        }

        // A local function is one too when it is registered as a method group, as in unit.OnCompleted(NotifyAsync), or
        // called from a registered lambda, as in unit.OnCompleted(() => NotifyAsync(id)).
        return function is LocalFunctionStatementSyntax localFunction
            && ReferencesTo(model, localFunction, cancellationToken)
                .Any(reference =>
                    (
                        reference.Parent is ArgumentSyntax argument
                        && IsCallbackRegistration(model, argument, unitOfWorkType, cancellationToken)
                    )
                    || reference
                        .Ancestors()
                        .TakeWhile(ancestor => !ControlFlow.IsMember(ancestor))
                        .Any(ancestor =>
                            ancestor is AnonymousFunctionExpressionSyntax
                            && IsCompletionCallback(model, ancestor, unitOfWorkType, cancellationToken)
                        )
                );
    }

    /// <summary>Every use of a local function outside its own body.</summary>
    public static IEnumerable<IdentifierNameSyntax> ReferencesTo(
        SemanticModel model,
        LocalFunctionStatementSyntax function,
        CancellationToken cancellationToken
    ) =>
        model.GetDeclaredSymbol(function, cancellationToken) is { } symbol
            ? _NamesBoundTo(model, function, function.Identifier.ValueText, symbol, cancellationToken)
                .Where(name => !function.Span.Contains(name.Span))
            : [];

    private static IEnumerable<IdentifierNameSyntax> _NamesBoundTo(
        SemanticModel model,
        SyntaxNode declaration,
        string name,
        ISymbol symbol,
        CancellationToken cancellationToken
    ) =>
        _EnclosingScope(declaration)
            .DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Where(identifier =>
                string.Equals(identifier.Identifier.ValueText, name, StringComparison.Ordinal)
                && SymbolEqualityComparer.Default.Equals(
                    model.GetSymbolInfo(identifier, cancellationToken).Symbol,
                    symbol
                )
            );

    /// <summary>Whether a name bound to <paramref name="symbol"/> is passed to <c>OnCompleted</c> or <c>OnFailed</c>.</summary>
    private static bool _IsRegisteredByName(
        SemanticModel model,
        SyntaxNode declaration,
        string name,
        ISymbol symbol,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    ) =>
        _NamesBoundTo(model, declaration, name, symbol, cancellationToken)
            .Any(identifier =>
                identifier.Parent is ArgumentSyntax argument
                && IsCallbackRegistration(model, argument, unitOfWorkType, cancellationToken)
            );

    /// <summary>
    /// The member that bounds a local's uses: the enclosing method, property, or other member, or the whole file for
    /// top-level statements, whose locals span every global statement.
    /// </summary>
    private static SyntaxNode _EnclosingScope(SyntaxNode node) =>
        node.Ancestors().FirstOrDefault(ancestor => ancestor is MemberDeclarationSyntax and not GlobalStatementSyntax)
        ?? node.SyntaxTree.GetRoot();

    public static bool IsCallbackRegistration(
        SemanticModel model,
        ArgumentSyntax argument,
        INamedTypeSymbol unitOfWorkType,
        CancellationToken cancellationToken
    )
    {
        if (argument.Parent?.Parent is not InvocationExpressionSyntax registration)
        {
            return false;
        }

        return model.GetSymbolInfo(registration, cancellationToken).Symbol is IMethodSymbol method
            && _CallbackMembers.Contains(method.Name)
            && (
                SymbolEqualityComparer.Default.Equals(method.ContainingType, unitOfWorkType)
                || method.ContainingType.AllInterfaces.Contains(unitOfWorkType, SymbolEqualityComparer.Default)
            );
    }

    private static bool _IsDefinitelyAssigned(
        SemanticModel model,
        InvocationExpressionSyntax call,
        SyntaxNode declaration,
        ISymbol local
    )
    {
        // Inside a lambda or local function the analysis does not treat a captured local as assigned on entry. The local
        // must instead be assigned where the outermost function between the call and the declaration is created.
        SyntaxNode region = call;

        foreach (var ancestor in call.Ancestors())
        {
            if (ancestor.Span.Contains(declaration.Span))
            {
                break;
            }

            if (ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
            {
                region = ancestor;
            }
        }

        var dataFlow = region switch
        {
            StatementSyntax statement => model.AnalyzeDataFlow(statement),
            ExpressionSyntax expression => model.AnalyzeDataFlow(expression),
            _ => null,
        };

        // When the region cannot be analyzed, do not drop the unit on a guess.
        return dataFlow is not { Succeeded: true }
            || dataFlow.DefinitelyAssignedOnEntry.Contains(local, SymbolEqualityComparer.Default);
    }

    /// <summary>
    /// Whether a statement that runs on every path to the call has already ended the unit. Only statements that sit
    /// directly in a block enclosing the call count; a rollback inside an early-exit branch leaves the unit live on the
    /// path that reaches the call. The walk continues out of a lambda, because its body cannot run before the lambda is
    /// created, but stops at a local function, which can be called from anywhere.
    /// </summary>
    private static bool _EndedBefore(InvocationExpressionSyntax call, Func<ExpressionSyntax, bool> isUnit)
    {
        SyntaxNode current = call;

        foreach (var ancestor in call.Ancestors())
        {
            if (ancestor is LocalFunctionStatementSyntax || ControlFlow.IsMember(ancestor))
            {
                return false;
            }

            // The try block may have ended the unit before it failed, and no one can tell.
            if (
                ancestor is CatchClauseSyntax or FinallyClauseSyntax
                && ancestor.Parent is TryStatementSyntax attempt
                && _Ends(attempt.Block, isUnit)
            )
            {
                return true;
            }

            foreach (var statement in ControlFlow.StatementsOf(ancestor) ?? [])
            {
                if (statement.SpanStart >= current.SpanStart)
                {
                    break;
                }

                if (_Ends(statement, isUnit))
                {
                    return true;
                }
            }

            current = ancestor;
        }

        return false;
    }

    /// <summary>
    /// Whether the unit has ended wherever code after <paramref name="statement"/> runs: every branch ends it or leaves,
    /// as in <c>if (saved) { await unit.CompleteAsync(); } else { await unit.RollbackAsync(); }</c>.
    /// </summary>
    private static bool _Ends(StatementSyntax statement, Func<ExpressionSyntax, bool> isUnit) =>
        statement switch
        {
            ExpressionStatementSyntax { Expression: var expression } => _Ends(expression, isUnit),
            LocalDeclarationStatementSyntax local => local.Declaration.Variables.Any(variable =>
                variable.Initializer is { Value: var value } && _Ends(value, isUnit)
            ),
            BlockSyntax block => block.Statements.Any(inner => _Ends(inner, isUnit)),
            IfStatementSyntax { Else: { } @else } branch => _EndsOrExits(branch.Statement, isUnit)
                && _EndsOrExits(@else.Statement, isUnit),
            SwitchStatementSyntax @switch => @switch.Sections.Any(_IsDefault)
                && @switch.Sections.All(section => _Ends(section, isUnit)),
            TryStatementSyntax attempt => (attempt.Finally is { Block: var last } && _Ends(last, isUnit))
                || (
                    _Ends(attempt.Block, isUnit) && attempt.Catches.All(handler => _EndsOrExits(handler.Block, isUnit))
                ),
            UsingStatementSyntax @using => (@using.Expression is { } resource && isUnit(resource))
                || _Ends(@using.Statement, isUnit),
            LockStatementSyntax @lock => _Ends(@lock.Statement, isUnit),
            _ => false,
        };

    private static bool _EndsOrExits(StatementSyntax statement, Func<ExpressionSyntax, bool> isUnit) =>
        ControlFlow.Exits(statement) || _Ends(statement, isUnit);

    /// <summary>
    /// Whether a switch section ends the unit before it leaves the switch. A <see langword="break"/> leaves the switch and not the
    /// method, so it is no exit, and one that sits deeper in the section can skip the statement that ends the unit.
    /// </summary>
    private static bool _Ends(SwitchSectionSyntax section, Func<ExpressionSyntax, bool> isUnit)
    {
        var statements = section.Statements.SelectMany(statement =>
            statement is BlockSyntax block ? (IEnumerable<StatementSyntax>)block.Statements : [statement]
        );

        foreach (var statement in statements)
        {
            if (_BreaksOf(statement).Any(leave => !_EndsBefore(leave, isUnit)))
            {
                return false;
            }

            if (_Ends(statement, isUnit))
            {
                return true;
            }

            if (ControlFlow.Exits(statement))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsDefault(SwitchSectionSyntax section) =>
        section.Labels.Any(label => label.IsKind(SyntaxKind.DefaultSwitchLabel));

    /// <summary>The statements that leave the switch from inside <paramref name="statement"/>.</summary>
    private static IEnumerable<StatementSyntax> _BreaksOf(StatementSyntax statement) =>
        ControlFlow.JumpsIn(statement).Where(jump => jump is BreakStatementSyntax);

    private static bool _EndsBefore(StatementSyntax leave, Func<ExpressionSyntax, bool> isUnit) =>
        (leave.Parent is null ? null : ControlFlow.StatementsOf(leave.Parent))
            ?.TakeWhile(statement => statement != leave)
            .Any(statement => _Ends(statement, isUnit))
            is true;

    private static bool _Ends(ExpressionSyntax expression, Func<ExpressionSyntax, bool> isUnit) =>
        expression switch
        {
            AwaitExpressionSyntax awaited => _Ends(awaited.Expression, isUnit),
            ParenthesizedExpressionSyntax parenthesized => _Ends(parenthesized.Expression, isUnit),
            AssignmentExpressionSyntax assignment => _Ends(assignment.Right, isUnit),
            ConditionalExpressionSyntax conditional => _Ends(conditional.WhenTrue, isUnit)
                && _Ends(conditional.WhenFalse, isUnit),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } => access
                .Name
                .Identifier
                .ValueText
                is "ConfigureAwait"
                ? _Ends(access.Expression, isUnit)
                : _CompletionMembers.Contains(access.Name.Identifier.ValueText) && isUnit(access.Expression),
            _ => false,
        };

    private static bool _IsReferenceTo(
        SemanticModel model,
        ExpressionSyntax expression,
        ISymbol symbol,
        CancellationToken cancellationToken
    ) =>
        expression is IdentifierNameSyntax identifier
        && string.Equals(identifier.Identifier.ValueText, symbol.Name, StringComparison.Ordinal)
        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, symbol);

    private static bool _IsPrimaryConstructorParameter(IParameterSymbol parameter) =>
        parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
        && constructor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is TypeDeclarationSyntax);
}
