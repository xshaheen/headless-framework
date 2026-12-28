// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>
/// Recognizes what a test writes with a mocking library. No rule reports it: a mocked unit has no transaction to join,
/// and a call that sets up or verifies a mock sends nothing.
/// </summary>
internal static class Mocks
{
    private static readonly HashSet<string> _Libraries =
    [
        with(StringComparer.Ordinal),
        "NSubstitute",
        "Moq",
        "FakeItEasy",
    ];

    /// <summary>Whether a mocking library declares <paramref name="symbol"/>, such as <c>Substitute.For</c>.</summary>
    public static bool Declares(ISymbol? symbol)
    {
        var @namespace = symbol?.ContainingNamespace;

        while (@namespace?.ContainingNamespace is { IsGlobalNamespace: false } parent)
        {
            @namespace = parent;
        }

        return @namespace is not null && _Libraries.Contains(@namespace.Name);
    }

    /// <summary>
    /// Whether the call only describes a call, as in <c>queue.Received(1).EnqueueAsync(…)</c>,
    /// <c>queue.EnqueueAsync(…).Returns(…)</c>, and <c>mock.Verify(queue =&gt; queue.EnqueueAsync(…))</c>.
    /// </summary>
    public static bool IsSetupOrCheck(IInvocationOperation call)
    {
        // An extension member takes its receiver as the first argument.
        if (_IsLibraryCall(call.Instance ?? call.Arguments.FirstOrDefault()?.Value))
        {
            return true;
        }

        for (var parent = call.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IArgumentOperation { Parent: var target })
            {
                return _IsLibraryCall(target);
            }
        }

        return false;
    }

    // Substitute.For creates the mock; a call on what it returns is an ordinary call.
    private static bool _IsLibraryCall(IOperation? operation) =>
        operation is IInvocationOperation { TargetMethod: { ContainingType.Name: not "Substitute" } method }
        && Declares(method);
}
