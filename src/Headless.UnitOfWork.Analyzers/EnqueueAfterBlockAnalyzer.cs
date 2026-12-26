// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Reports a message or a job enqueued after a block that owned a transaction, in the same method. The work has
/// committed and the enqueue can still be lost.
/// </summary>
/// <remarks>
/// A publish through <c>IBus</c> is not reported: a signal that can be lost belongs after the block. An enqueue on the
/// path where the block failed is not reported either, because the block could not have kept it. The rule reports only a
/// path it can follow; a condition on the block's result that it cannot read as success keeps it silent.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EnqueueAfterBlockAnalyzer : DiagnosticAnalyzer
{
    internal static ImmutableArray<EnqueueRule> Enqueues { get; } =
    [
        new(
            "Headless.Messaging.IQueue",
            ["EnqueueAsync"],
            "unit.Outbox",
            ", with the topic declared as a CommittedTopic"
        ),
        new(
            "Headless.Jobs.IJobScheduler",
            [
                "EnqueueAsync",
                "ScheduleAsync",
                "ScheduleAfterAsync",
                "ScheduleRecurringAsync",
                "ScheduleKeyedAsync",
                "ReplaceKeyedAsync",
            ],
            "unit.Jobs"
        ),
        new(
            "Headless.Jobs.ITimeJobManager`1",
            ["AddAsync", "AddIdempotentAsync", "AddBatchAsync", "ScheduleKeyedAsync"],
            "unit.TimeJobs"
        ),
        new("Headless.Jobs.ICronJobManager`1", ["AddAsync", "AddBatchAsync"], "unit.CronJobs"),
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.EnqueueAfterBlock];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(_OnCompilationStart);
    }

    private static void _OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (UnitOfWorkBlock.Find(context.Compilation) is not { } blocks)
        {
            return;
        }

        var rules = ImmutableDictionary.CreateBuilder<ISymbol, EnqueueRule>(SymbolEqualityComparer.Default);

        foreach (var rule in Enqueues)
        {
            if (context.Compilation.GetTypeByMetadataName(rule.ReceiverMetadataName) is { } receiver)
            {
                rules[receiver] = rule;
            }
        }

        if (rules.Count == 0)
        {
            return;
        }

        var resolved = rules.ToImmutable();
        var names = resolved.Values.SelectMany(rule => rule.Members).ToImmutableHashSet(StringComparer.Ordinal);

        context.RegisterOperationAction(
            operation => _AnalyzeInvocation(operation, resolved, names, blocks),
            OperationKind.Invocation
        );
    }

    private static void _AnalyzeInvocation(
        OperationAnalysisContext context,
        ImmutableDictionary<ISymbol, EnqueueRule> rules,
        ImmutableHashSet<string> names,
        UnitOfWorkBlock blocks
    )
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;

        // Every invocation in the compilation reaches this point, so reject on the member name before any symbol work.
        if (
            !names.Contains(method.Name)
            || invocation.Syntax is not InvocationExpressionSyntax call
            || invocation.SemanticModel is not { } model
            || ExtendedMember.TypeOf(method) is not INamedTypeSymbol type
            || !rules.TryGetValue(type.OriginalDefinition, out var rule)
            || !rule.Members.Contains(method.Name)
            || Mocks.IsSetupOrCheck(invocation)
            || !new PathAfterBlock(model, blocks, context.CancellationToken).Follows(call)
            // A call with a unit in scope has a rule of its own.
            || UnitScope.Find(model, call, blocks.UnitOfWorkType, context.CancellationToken) is not null
        )
        {
            return;
        }

        var receiver =
            type.TypeArguments.Length == 0
                ? rule.Receiver
                : rule.Receiver + "<" + type.TypeArguments[0].ToMinimalDisplayString(model, call.SpanStart) + ">()";

        context.ReportDiagnostic(
            Diagnostic.Create(
                DiagnosticDescriptors.EnqueueAfterBlock,
                call.GetLocation(),
                method.Name,
                receiver + "." + method.Name,
                rule.Remark
            )
        );
    }

    /// <summary>One type that enqueues on its own.</summary>
    /// <param name="ReceiverMetadataName">Metadata name of the type that enqueues on its own.</param>
    /// <param name="Members">The members that create a message or a job. One that cancels or signals is no enqueue.</param>
    /// <param name="Receiver">What to write inside the block instead.</param>
    /// <param name="Remark">What else the call inside the block needs, as the end of the message.</param>
    internal sealed record EnqueueRule(
        string ReceiverMetadataName,
        ImmutableHashSet<string> Members,
        string Receiver,
        string Remark = ""
    );
}
