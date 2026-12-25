// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>The success value of an operation that returns no value.</summary>
[PublicAPI]
public static class Result
{
    /// <summary>Returned by a method whose return type is <c>Result&lt;Success&gt;</c>: <c>return Result.Success;</c>.</summary>
    public static readonly Success Success;
}
