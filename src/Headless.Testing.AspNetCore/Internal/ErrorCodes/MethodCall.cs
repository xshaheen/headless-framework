// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>One call a method body makes.</summary>
/// <param name="Method">The method the body names.</param>
/// <param name="Kind">How the body uses it.</param>
/// <param name="IsVirtual">Whether the receiver decides which method runs.</param>
/// <param name="Receiver">The instance; for a static abstract member, a value of the type that implements it.</param>
/// <param name="Arguments">The arguments in the order of the parameters; empty for a delegate.</param>
internal sealed record MethodCall(
    MethodBase Method,
    CallKind Kind,
    bool IsVirtual,
    StackValue? Receiver,
    StackValue[] Arguments
);

internal enum CallKind
{
    /// <summary>The method runs.</summary>
    Call = 0,

    /// <summary>The constructor runs and creates the object.</summary>
    New = 1,

    /// <summary>A delegate to the method is created. It is assumed to run.</summary>
    Reference = 2,
}
