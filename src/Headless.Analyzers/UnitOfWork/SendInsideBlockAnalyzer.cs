// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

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
    private const string _HttpSend = "Send";
    private const string _HttpSendAsync = "SendAsync";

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
                _HttpSendAsync,
            ]
        ),
        (_HttpMessageInvoker, [_HttpSend, _HttpSendAsync]),
    ];

    /// <summary>The HTTP methods that write. A request with any other method, or one built out of sight, is not reported.</summary>
    private static readonly ImmutableHashSet<string> _HttpWrites = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "Post",
        "Put",
        "Patch",
        "Delete"
    );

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
            || !_IsInsideBlock(model, call, blocks, out var unit, context.CancellationToken)
            || (method.Name is _HttpSend or _HttpSendAsync && _IsHttp(type) && !_Writes(invocation))
        )
        {
            return;
        }

        // A discarded unit, or a block that takes none, has no name to write through, so the message shows the usual one.
        var unitName = unit?.Name.All(character => character == '_') is false ? unit.Name : "unit";

        context.ReportDiagnostic(
            Diagnostic.Create(DiagnosticDescriptors.SendInsideBlock, call.GetLocation(), method.Name, unitName)
        );
    }

    /// <summary>Whether a block that may run again is sure to run the call, with the unit the block receives, if any.</summary>
    private static bool _IsInsideBlock(
        SemanticModel model,
        InvocationExpressionSyntax call,
        UnitOfWorkBlock blocks,
        out IParameterSymbol? unit,
        CancellationToken cancellationToken
    )
    {
        unit = null;

        foreach (var ancestor in call.Ancestors())
        {
            if (ControlFlow.IsMember(ancestor))
            {
                return false;
            }

            if (!ControlFlow.IsFunction(ancestor))
            {
                continue;
            }

            if (UnitScope.IsCompletionCallback(model, ancestor, blocks.UnitOfWorkType, cancellationToken))
            {
                return false;
            }

            if (ancestor is LocalFunctionStatementSyntax local)
            {
                if (!UnitScope.ReferencesTo(model, local, cancellationToken).Any(_IsCalled))
                {
                    return false;
                }

                continue;
            }

            if (ancestor is not AnonymousFunctionExpressionSyntax lambda)
            {
                continue;
            }

            if (blocks.IsBody(model, lambda, out unit, cancellationToken))
            {
                // Only the unit can end the block early or say that it must not run again.
                return unit is null
                    || (
                        !UnitScope.IsEndedBefore(model, call, unit, cancellationToken)
                        && !_PreventsRetry(model, call, lambda, unit, [], cancellationToken)
                    );
            }

            if (!_IsRunByItsReceiver(model, lambda, cancellationToken))
            {
                return false;
            }
        }

        return false;
    }

    private static bool _IsCalled(IdentifierNameSyntax reference) => reference.Parent is InvocationExpressionSyntax;

    /// <summary>
    /// Whether a lambda in the block goes to a call that gives back a task or a sequence, as in <c>Task.WhenAll(users.Select(user =&gt;
    /// …))</c> or <c>retry.ExecuteAsync(() =&gt; …)</c>. One that is stored, or given to any other call, such as
    /// <c>afterCommit.Add(() =&gt; …)</c>, can run after the block.
    /// </summary>
    private static bool _IsRunByItsReceiver(
        SemanticModel model,
        AnonymousFunctionExpressionSyntax lambda,
        CancellationToken cancellationToken
    ) =>
        UnitOfWorkBlock.TargetOf(lambda) is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
        && model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol { ReturnType: var returned }
        && (_IsTask(returned) || _IsSequence(returned) || returned.AllInterfaces.Any(_IsSequence));

    private static bool _IsTask(ITypeSymbol type) =>
        type.Name is "Task" or "ValueTask"
        && string.Equals(
            type.ContainingNamespace?.ToDisplayString(),
            "System.Threading.Tasks",
            StringComparison.Ordinal
        );

    private static bool _IsSequence(ITypeSymbol type) =>
        type.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
        || type.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.IAsyncEnumerable<T>";

    /// <summary>
    /// Whether the block says that it must not run again whenever it runs <paramref name="call"/>, before the call or after
    /// it. A call inside a local function counts when every call of that function does.
    /// </summary>
    private static bool _PreventsRetry(
        SemanticModel model,
        InvocationExpressionSyntax call,
        AnonymousFunctionExpressionSyntax block,
        IParameterSymbol unit,
        HashSet<SyntaxNode> visited,
        CancellationToken cancellationToken
    )
    {
        if (ControlFlow.RunsWith(call, IsBoundary).Any(Prevents))
        {
            return true;
        }

        foreach (var ancestor in call.Ancestors().TakeWhile(node => node != block))
        {
            // The handler of a try block runs after a part of it that nobody can tell.
            if (
                ancestor is TryStatementSyntax attempt
                && !attempt.Block.Span.Contains(call.Span)
                && Prevents(attempt.Block)
            )
            {
                return true;
            }

            if (ancestor is LocalFunctionStatementSyntax local)
            {
                // Two functions that call each other lead back here, and the calls from outside them decide.
                return !visited.Add(local)
                    || UnitScope
                        .ReferencesTo(model, local, cancellationToken)
                        .Where(_IsCalled)
                        .All(reference =>
                            _PreventsRetry(
                                model,
                                (InvocationExpressionSyntax)reference.Parent!,
                                block,
                                unit,
                                visited,
                                cancellationToken
                            )
                        );
            }
        }

        return false;

        bool IsBoundary(SyntaxNode node) => node == block || node is LocalFunctionStatementSyntax;

        bool Prevents(SyntaxNode node) =>
            ControlFlow
                .CallsThatRan(node)
                .Any(candidate =>
                    candidate.Expression
                        is MemberAccessExpressionSyntax
                        {
                            Name.Identifier.ValueText: "PreventRetry",
                            Expression: IdentifierNameSyntax receiver,
                        }
                    && SymbolEqualityComparer.Default.Equals(
                        model.GetSymbolInfo(receiver, cancellationToken).Symbol,
                        unit
                    )
                );
    }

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
            && (
                creation.Arguments.Any(argument => _IsWriteMethod(argument.Value))
                || creation.Initializer?.Initializers.Any(member =>
                    member is ISimpleAssignmentOperation assignment && _IsWriteMethod(assignment.Value)
                )
                    is true
            );
    }

    /// <summary>Whether the value is <c>HttpMethod.Post</c>, <c>new HttpMethod("POST")</c>, or <c>HttpMethod.Parse("POST")</c>.</summary>
    private static bool _IsWriteMethod(IOperation value)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        if (!string.Equals(value.Type?.ToDisplayString(), _HttpMethod, StringComparison.Ordinal))
        {
            return false;
        }

        return value switch
        {
            IPropertyReferenceOperation { Property.Name: var name } => _HttpWrites.Contains(name),
            IObjectCreationOperation { Arguments: { Length: 1 } arguments } => _IsWriteName(arguments[0].Value),
            IInvocationOperation { TargetMethod.Name: "Parse", Arguments: { Length: 1 } arguments } => _IsWriteName(
                arguments[0].Value
            ),
            _ => false,
        };
    }

    private static bool _IsWriteName(IOperation value)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        return value.ConstantValue is { HasValue: true, Value: string name } && _HttpWrites.Contains(name);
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
