// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace System.Runtime.CompilerServices;

/// <summary>
/// Makes the compiler leave suspending one method to the runtime. The compiler knows it by name, and the runtime keeps its
/// own copy internal.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) : Attribute
{
    public bool RuntimeAsync { get; } = runtimeAsync;
}
