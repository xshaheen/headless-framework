// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>The value of a <see cref="Result{T}"/> whose operation succeeds with nothing to return.</summary>
[PublicAPI]
public readonly record struct Success
{
    /// <inheritdoc/>
    public override string ToString() => nameof(Success);
}
