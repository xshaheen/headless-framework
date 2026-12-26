// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>The types of one compilation whose value says whether an operation succeeded.</summary>
internal sealed class OutcomeTypes
{
    private static readonly string[] _ResultNames = ["Headless.Primitives.Result", "Headless.Primitives.Result`1"];

    private static readonly string[] _SendNames =
    [
        "Headless.Emails.SendSingleEmailResponse",
        "Headless.Emails.SendBatchEmailResponse",
        "Headless.Sms.SendSingleSmsResponse",
        "Headless.Sms.SendBulkSmsResponse",
        "Headless.PushNotifications.PushNotificationResponse",
        "Headless.PushNotifications.BatchPushNotificationResponse",
        "Headless.PushNotifications.Firebase.FcmSendResult",
        "Headless.PushNotifications.Firebase.FcmBatchSendResult",
        "Headless.PushNotifications.Apns.ApnsSendResult",
        "Headless.PushNotifications.Apns.ApnsBatchSendResult",
        "Headless.PushNotifications.Apns.ApnsBroadcastResult",
    ];

    private static readonly string[] _TaskNames =
    [
        "System.Threading.Tasks.Task`1",
        "System.Threading.Tasks.ValueTask`1",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1",
    ];

    private readonly ImmutableArray<INamedTypeSymbol> _results;
    private readonly ImmutableArray<INamedTypeSymbol> _sends;
    private readonly ImmutableArray<INamedTypeSymbol> _tasks;
    private readonly INamedTypeSymbol? _plainTask;

    private OutcomeTypes(
        Compilation compilation,
        ImmutableArray<INamedTypeSymbol> results,
        ImmutableArray<INamedTypeSymbol> sends
    )
    {
        _results = results;
        _sends = sends;
        _tasks = TypeLookup.Resolve(compilation, _TaskNames);
        _plainTask = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
    }

    /// <summary>Resolves the types, or returns <see langword="null"/> when the compilation references none of them.</summary>
    public static OutcomeTypes? Find(Compilation compilation)
    {
        var results = TypeLookup.Resolve(compilation, _ResultNames);
        var sends = TypeLookup.Resolve(compilation, _SendNames);

        return results.IsEmpty && sends.IsEmpty ? null : new OutcomeTypes(compilation, results, sends);
    }

    /// <summary>
    /// Returns the outcome type that <paramref name="type"/> is or, for a task, that it produces; otherwise
    /// <see langword="null"/>.
    /// </summary>
    public INamedTypeSymbol? GetOutcome(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { SpecialType: SpecialType.None } named)
        {
            return null;
        }

        if (named.Arity == 1 && TypeLookup.Contains(_tasks, named))
        {
            if (named.TypeArguments[0] is not INamedTypeSymbol produced)
            {
                return null;
            }

            named = produced;
        }

        return IsResult(named) || TypeLookup.Contains(_sends, named) ? named : null;
    }

    public bool IsResult(INamedTypeSymbol type) => TypeLookup.Contains(_results, type);

    /// <summary>Whether <paramref name="type"/> is the <c>Task</c> that carries no value.</summary>
    public bool IsPlainTask(ITypeSymbol? type) =>
        SymbolEqualityComparer.Default.Equals(type, _plainTask) && type is not null;
}
