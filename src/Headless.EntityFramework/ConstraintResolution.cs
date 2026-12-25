// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.EntityFramework;

/// <summary>
/// The answer of a <c>RunOrResolveAsync</c> resolver: the value the call returns, or the error it throws.
/// <see langword="null" /> declines, so the original exception propagates.
/// </summary>
/// <remarks>
/// A value and an <see cref="Primitives.Error" /> convert implicitly, and a <see langword="null" /> value converts to a
/// declined answer. A resolver can therefore return the entity <c>SingleOrDefaultAsync</c> finds directly. A value type
/// has no such <see langword="null" />: query a nullable value and return <see langword="null" /> yourself, or a missing
/// row answers with <see langword="default" />. When <typeparamref name="TResult" /> is an interface, call the
/// constructor for a row that exists, because C# applies no implicit conversion from an interface.
/// </remarks>
/// <typeparam name="TResult">The type of the value the call returns.</typeparam>
[PublicAPI]
public sealed class ConstraintResolution<TResult>
{
    /// <summary>Answers with the value the call returns.</summary>
    /// <param name="value">The value to return.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value" /> is <see langword="null" />.</exception>
    public ConstraintResolution(TResult value)
    {
        Value = Argument.IsNotNull(value);
    }

    /// <summary>Answers with the error the call throws as its exception.</summary>
    /// <param name="error">The error to throw.</param>
    /// <exception cref="ArgumentNullException"><paramref name="error" /> is <see langword="null" />.</exception>
    public ConstraintResolution(Error error)
    {
        Error = Argument.IsNotNull(error);
    }

    /// <summary>The value to return. It is meaningful only when <see cref="Error" /> is <see langword="null" />.</summary>
    public TResult? Value { get; }

    /// <summary>The error to throw, or <see langword="null" /> when the answer is a value.</summary>
    public Error? Error { get; }

#pragma warning disable CA2225 // The two constructors are the named alternates; a From method would be a second way to say the same.
    /// <summary>Converts a value to an answer, and <see langword="null" /> to a declined one.</summary>
    /// <param name="value">The value to return, or <see langword="null" /> to decline.</param>
    public static implicit operator ConstraintResolution<TResult>?(TResult? value)
    {
        return value is null ? null : new(value);
    }

    /// <summary>Converts an error to an answer, and <see langword="null" /> to a declined one.</summary>
    /// <param name="error">The error to throw, or <see langword="null" /> to decline.</param>
    public static implicit operator ConstraintResolution<TResult>?(Error? error)
    {
        return error is null ? null : new(error);
    }
#pragma warning restore CA2225
}
