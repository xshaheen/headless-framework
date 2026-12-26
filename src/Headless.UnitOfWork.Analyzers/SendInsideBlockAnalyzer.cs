// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Reports an email, SMS, or push send, or an HTTP write, inside a block that owns a transaction. The block can
/// roll back or run again, and neither takes the send back.
/// </summary>
/// <remarks>
/// It sees a call written in the block, not one behind a method the block calls. It stays silent where it cannot tell
/// that the call runs in the block: in a callback the unit runs after it ends, and in a lambda that nothing in the block
/// is seen to run.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SendInsideBlockAnalyzer : DiagnosticAnalyzer
{
    private const string _HttpClient = "System.Net.Http.HttpClient";
    private const string _HttpMessageInvoker = "System.Net.Http.HttpMessageInvoker";
    private const string _HttpMethod = "System.Net.Http.HttpMethod";
    private const string _HttpSend = "SendAsync";

    /// <summary>The types that send, by metadata name, with the members that do. The tests check both against the real types.</summary>
    internal static ImmutableArray<(string Type, ImmutableHashSet<string> Members)> Senders { get; } =
    [
        ("Headless.Emails.IEmailSender", ["SendAsync"]),
        ("Headless.Emails.IBatchEmailSender", ["SendBatchAsync"]),
        ("Headless.Sms.ISmsSender", ["SendAsync"]),
        ("Headless.Sms.IBulkSmsSender", ["SendBulkAsync"]),
        ("Headless.PushNotifications.IPushNotificationService", ["SendToDeviceAsync", "SendMulticastAsync"]),
        (
            "Headless.PushNotifications.Apns.IApnsPushNotificationService",
            ["SendAsync", "SendMulticastAsync", "SendBroadcastAsync"]
        ),
        (
            "Headless.PushNotifications.Firebase.IFcmPushNotificationService",
            ["SendAsync", "SendMulticastAsync", "SendToTopicAsync", "SendToConditionAsync"]
        ),
        (
            _HttpClient,
            [
                "PostAsync",
                "PutAsync",
                "PatchAsync",
                "DeleteAsync",
                "PostAsJsonAsync",
                "PutAsJsonAsync",
                "PatchAsJsonAsync",
                "DeleteFromJsonAsync",
                _HttpSend,
            ]
        ),
        (_HttpMessageInvoker, [_HttpSend]),
    ];

    /// <summary>The HTTP methods that write. A request with any other method, or one built out of sight, is not reported.</summary>
    private static readonly ImmutableHashSet<string> _HttpWrites = ["Post", "Put", "Patch", "Delete"];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.SendInsideBlock];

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

        var senders = ImmutableDictionary.CreateBuilder<ISymbol, ImmutableHashSet<string>>(
            SymbolEqualityComparer.Default
        );

        foreach (var (type, members) in Senders)
        {
            if (context.Compilation.GetTypeByMetadataName(type) is { } sender)
            {
                senders[sender] = members;
            }
        }

        var resolved = senders.ToImmutable();
        var names = Senders.SelectMany(entry => entry.Members).ToImmutableHashSet(StringComparer.Ordinal);

        context.RegisterOperationAction(
            operation => _AnalyzeInvocation(operation, resolved, names, blocks),
            OperationKind.Invocation
        );
    }

    private static void _AnalyzeInvocation(
        OperationAnalysisContext context,
        ImmutableDictionary<ISymbol, ImmutableHashSet<string>> senders,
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
            || ExtendedMember.TypeOf(method) is not { } type
            || !senders.TryGetValue(type, out var members)
            || !members.Contains(method.Name)
            || Mocks.IsSetupOrCheck(invocation)
            || _EnclosingUnit(model, call, blocks, context.CancellationToken) is not { } unit
            || (
                string.Equals(method.Name, _HttpSend, StringComparison.Ordinal) && _IsHttp(type) && !_Writes(invocation)
            )
        )
        {
            return;
        }

        // A discarded unit has no name to write through, so the message shows the usual one.
        var unitName = unit.Name.All(character => character == '_') ? "unit" : unit.Name;

        context.ReportDiagnostic(
            Diagnostic.Create(DiagnosticDescriptors.SendInsideBlock, call.GetLocation(), method.Name, unitName)
        );
    }

    /// <summary>The unit of the block that is sure to run the call, unless the block said it must not run again.</summary>
    private static IParameterSymbol? _EnclosingUnit(
        SemanticModel model,
        InvocationExpressionSyntax call,
        UnitOfWorkBlock blocks,
        CancellationToken cancellationToken
    )
    {
        foreach (var ancestor in call.Ancestors())
        {
            if (ControlFlow.IsMember(ancestor))
            {
                return null;
            }

            if (!ControlFlow.IsFunction(ancestor))
            {
                continue;
            }

            if (UnitScope.IsCompletionCallback(model, ancestor, blocks.UnitOfWorkType, cancellationToken))
            {
                return null;
            }

            if (ancestor is not AnonymousFunctionExpressionSyntax lambda)
            {
                continue;
            }

            if (blocks.UnitOf(model, lambda, cancellationToken) is { } unit)
            {
                return
                    UnitScope.IsEndedBefore(model, call, unit, cancellationToken)
                    || _PreventsRetry(model, lambda, unit, cancellationToken)
                    ? null
                    : unit;
            }

            if (!_IsRunByItsReceiver(model, lambda, cancellationToken))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a lambda in the block goes to a call that gives something back, as in <c>Task.WhenAll(users.Select(user =&gt;
    /// …))</c> or <c>retry.ExecuteAsync(() =&gt; …)</c>. One that is stored, or given to a call that returns nothing, such
    /// as <c>afterCommit.Add(() =&gt; …)</c>, can run after the block.
    /// </summary>
    private static bool _IsRunByItsReceiver(
        SemanticModel model,
        AnonymousFunctionExpressionSyntax lambda,
        CancellationToken cancellationToken
    ) =>
        UnitOfWorkBlock.TargetOf(lambda) is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
        && model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol { ReturnsVoid: false };

    private static bool _PreventsRetry(
        SemanticModel model,
        AnonymousFunctionExpressionSyntax block,
        IParameterSymbol unit,
        CancellationToken cancellationToken
    ) =>
        ControlFlow
            .CallsThatRan(block.Body)
            .Any(call =>
                call.Expression
                    is MemberAccessExpressionSyntax
                    {
                        Name.Identifier.ValueText: "PreventRetry",
                        Expression: IdentifierNameSyntax receiver,
                    }
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(receiver, cancellationToken).Symbol, unit)
            );

    private static bool _IsHttp(ITypeSymbol type) => type.ToDisplayString() is _HttpClient or _HttpMessageInvoker;

    /// <summary>Whether the request is seen to be built with a method that writes, in the call or in its local's initializer.</summary>
    private static bool _Writes(IInvocationOperation send)
    {
        var request = send.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value;

        while (request is IConversionOperation conversion)
        {
            request = conversion.Operand;
        }

        if (request is ILocalReferenceOperation { Local: var local })
        {
            request = _InitializerOf(local, send);
        }

        return request is IObjectCreationOperation creation
            && creation.Arguments.Any(argument =>
                argument.Value is IPropertyReferenceOperation { Property: var method }
                && string.Equals(method.ContainingType.ToDisplayString(), _HttpMethod, StringComparison.Ordinal)
                && _HttpWrites.Contains(method.Name)
            );
    }

    private static IOperation? _InitializerOf(ILocalSymbol local, IInvocationOperation use)
    {
        if (
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax declarator
            || declarator.Initializer is not { } initializer
            || declarator.SyntaxTree != use.Syntax.SyntaxTree
        )
        {
            return null;
        }

        var value = use.SemanticModel?.GetOperation(initializer.Value);

        return value is IConversionOperation conversion ? conversion.Operand : value;
    }
}
