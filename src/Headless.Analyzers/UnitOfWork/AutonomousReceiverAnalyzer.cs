// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a call to an autonomous receiver, such as <c>IBus.PublishAsync</c>, made while an <c>IUnitOfWork</c> is in
/// scope, and names the enlisted receiver on that unit that writes inside its transaction instead.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AutonomousReceiverAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic property holding the expression that reads the unit of work in scope, such as <c>unit</c>.</summary>
    internal const string UnitProperty = "Unit";

    /// <summary>
    /// Diagnostic property holding the enlisted receiver to write after the unit and a dot, such as <c>Outbox</c>. Present only
    /// when the rewritten call binds, so the code fix offers itself exactly when the swap is one-to-one.
    /// </summary>
    internal const string ReceiverProperty = "Receiver";

    /// <summary>
    /// Diagnostic property holding the member to call on the enlisted receiver when it is named differently, such as
    /// <c>SetAsync</c> for <c>SetAndCommitAsync</c>.
    /// </summary>
    internal const string MemberProperty = "Member";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [.. ReceiverRule.All.Select(rule => rule.Descriptor).Distinct()];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(_OnCompilationStart);
    }

    private static void _OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var unitOfWorkType = context.Compilation.GetTypeByMetadataName(UnitOfWorkBlock.UnitOfWorkMetadataName);

        if (unitOfWorkType is null)
        {
            return;
        }

        var rules = ImmutableArray.CreateBuilder<ResolvedRule>();

        foreach (var rule in ReceiverRule.All)
        {
            if (context.Compilation.GetTypeByMetadataName(rule.ReceiverMetadataName) is not { } receiver)
            {
                continue;
            }

            var enlisted = rule.EnlistedMetadataName is null
                ? null
                : context.Compilation.GetTypeByMetadataName(rule.EnlistedMetadataName);

            rules.Add(new ResolvedRule(rule, receiver, enlisted));
        }

        if (rules.Count == 0)
        {
            return;
        }

        var resolved = rules.ToImmutable();
        var memberNames = resolved.SelectMany(entry => entry.Rule.Members).ToImmutableHashSet(StringComparer.Ordinal);

        context.RegisterOperationAction(
            operationContext => _AnalyzeInvocation(operationContext, resolved, memberNames, unitOfWorkType),
            OperationKind.Invocation
        );
    }

    private static void _AnalyzeInvocation(
        OperationAnalysisContext context,
        ImmutableArray<ResolvedRule> rules,
        ImmutableHashSet<string> memberNames,
        INamedTypeSymbol unitOfWorkType
    )
    {
        var invocation = (IInvocationOperation)context.Operation;

        // Every invocation in the compilation reaches this point, so reject on the member name before any symbol work.
        if (
            !memberNames.Contains(invocation.TargetMethod.Name)
            || invocation.Syntax is not InvocationExpressionSyntax syntax
            || ExtendedMember.TypeOf(invocation.TargetMethod) is not INamedTypeSymbol extendedType
        )
        {
            return;
        }

        var match = _Match(rules, invocation.TargetMethod.Name, extendedType);

        if (match is null || invocation.SemanticModel is not { } model || Mocks.IsSetupOrCheck(invocation))
        {
            return;
        }

        var rule = match.Rule;

        var unit = UnitScope.Find(model, syntax, unitOfWorkType, context.CancellationToken);

        if (unit is null)
        {
            return;
        }

        var member = invocation.TargetMethod.Name;

        if (rule.Accessor is not { } accessor)
        {
            context.ReportDiagnostic(Diagnostic.Create(rule.Descriptor, syntax.GetLocation(), unit.Text, member));
            return;
        }

        var enlistedMember = ReceiverRule.EnlistedMember(member);
        var isRenamed = !string.Equals(enlistedMember, member, StringComparison.Ordinal);
        var properties = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);

        // The fix writes the unit's name, which does not compile until the block takes the unit.
        if (unit.IsNamed)
        {
            properties[UnitProperty] = unit.Text;
        }

        if (match.Enlisted is { } enlisted && _CanRewrite(enlisted, enlistedMember, model, syntax))
        {
            properties[ReceiverProperty] = accessor;

            if (isRenamed)
            {
                properties[MemberProperty] = enlistedMember;
            }
        }

        context.ReportDiagnostic(
            Diagnostic.Create(
                rule.Descriptor,
                syntax.GetLocation(),
                properties.ToImmutable(),
                unit.Text,
                unit.Text + "." + accessor + (isRenamed ? "." + enlistedMember : string.Empty)
            )
        );
    }

    private static ResolvedRule? _Match(
        ImmutableArray<ResolvedRule> rules,
        string memberName,
        INamedTypeSymbol extendedType
    )
    {
        foreach (var entry in rules)
        {
            if (
                entry.Rule.Members.Contains(memberName)
                && SymbolEqualityComparer.Default.Equals(extendedType.OriginalDefinition, entry.Receiver)
            )
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the same call binds on the enlisted receiver: the call's own arguments, with its receiver replaced by an
    /// expression of the enlisted type and its member by the enlisted one. An overload the enlisted receiver lacks, such
    /// as the <c>PublishOptions</c> overload, fails to bind and gets the diagnostic without a fix.
    /// </summary>
    private static bool _CanRewrite(
        INamedTypeSymbol enlisted,
        string enlistedMember,
        SemanticModel model,
        InvocationExpressionSyntax call
    )
    {
        if (call.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        var typedReceiver = SyntaxFactory.ParseExpression(
            "((" + enlisted.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")null!)"
        );
        var rewritten = call.WithExpression(
            memberAccess
                .WithExpression(typedReceiver)
                .WithName(memberAccess.Name.WithIdentifier(SyntaxFactory.Identifier(enlistedMember)))
        );

        return model
                .GetSpeculativeSymbolInfo(call.SpanStart, rewritten, SpeculativeBindingOption.BindAsExpression)
                .Symbol is IMethodSymbol;
    }

    /// <summary>A rule with its receiver type, and its enlisted type when the rule names one the compilation references.</summary>
    private sealed record ResolvedRule(ReceiverRule Rule, INamedTypeSymbol Receiver, INamedTypeSymbol? Enlisted);
}
