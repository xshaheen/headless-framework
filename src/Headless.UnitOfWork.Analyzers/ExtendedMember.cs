// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>Reads which type and which expression a call is written against, whichever way the member is declared.</summary>
internal static class ExtendedMember
{
    /// <summary>
    /// The type a member is called on: the receiver parameter of a classic or C# 14 extension member, otherwise the
    /// declaring type. Matching on it, not on the call's instance, keeps a call through a concrete implementation, such as
    /// the enlisted <c>UnitOfWorkOutbox</c>, out of the rules.
    /// </summary>
    public static ITypeSymbol? TypeOf(IMethodSymbol method)
    {
        if (method.IsExtensionMethod)
        {
            // The operation tree carries the unreduced method, whose first parameter is the receiver.
            return method.ReducedFrom is null ? method.Parameters.FirstOrDefault()?.Type : method.ReceiverType;
        }

        if (method.ContainingType is { IsExtension: true } extension)
        {
            return extension.ExtensionParameter?.Type;
        }

        return method.ContainingType;
    }

    /// <summary>Whether the member is an extension member, in either syntax.</summary>
    public static bool IsExtension(IMethodSymbol method) =>
        method.IsExtensionMethod || method.ContainingType is { IsExtension: true };

    /// <summary>The expression a member is called on, or <see langword="null"/> for a plain static call.</summary>
    public static IOperation? Receiver(IInvocationOperation invocation) =>
        invocation.Instance
        ?? (IsExtension(invocation.TargetMethod) ? invocation.Arguments.FirstOrDefault()?.Value : null);
}
