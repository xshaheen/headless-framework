// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless;

/// <summary>
/// Carries an <see cref="Primitives.Error"/> as an exception, for an error kind that has no exception type of its own: a
/// validation failure, a failed precondition, or an application's <see cref="CustomError"/>.
/// </summary>
/// <remarks>
/// <see cref="HeadlessResultExtensions.ToException"/> and <c>GetValueOrThrow()</c> create it. The API exception handler
/// answers it with the response the same error gets when a handler returns it.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public sealed class ErrorException(Error error) : Exception($"{Argument.IsNotNull(error).Code}: {error.Message}")
{
    /// <summary>The error that was thrown.</summary>
    public Error Error { get; } = error;
}
