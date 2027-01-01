// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// The outcome of an operation that returns no value and can fail for an expected reason: a success or an
/// <see cref="Error"/>. Use <see cref="Result{T}"/> when the operation returns a value.
/// </summary>
/// <remarks>
/// <para>
/// Return <see cref="Success"/> or the error itself: <c>return Result.Success;</c> or
/// <c>return OrderErrors.NotFound();</c>.
/// </para>
/// <para>
/// Read it with <see cref="TryGetError"/>: <c>if (result.TryGetError(out var error)) return error;</c>. The type is not a
/// C# union, so a <see langword="switch"/> over the error kinds takes the error, not the result.
/// <see cref="ThrowIfFailed"/> throws the error of a failed one.
/// </para>
/// <para>
/// <c>default(Result)</c> is neither outcome, and reading it throws <see cref="InvalidOperationException"/>. Equality,
/// <see cref="GetHashCode"/>, and <see cref="ToString"/> do not throw. The type is not a JSON contract: serializing one
/// throws <see cref="NotSupportedException"/>. Convert it to an HTTP response.
/// </para>
/// </remarks>
[MustUse("return it, check TryGetError, or call ThrowIfFailed()")]
[JsonConverter(typeof(ResultJsonConverter))]
[StructLayout(LayoutKind.Auto)]
public readonly record struct Result : IResultFactory<Result>
{
    private const byte _SuccessState = 1;
    private const byte _FailureState = 2;

    private readonly Error? _error;
    private readonly byte _state;

    private Result(Error? error, byte state)
    {
        _error = error;
        _state = state;
    }

    /// <summary>The successful result.</summary>
    public static Result Success => new(error: null, _SuccessState);

    /// <summary><see langword="true"/> when the operation succeeded.</summary>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public bool IsSuccess => _GetState() == _SuccessState;

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The reason the operation failed.</param>
    /// <returns>A failed result carrying <paramref name="error"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static Result Failure(Error error) => new(Argument.IsNotNull(error), _FailureState);

    /// <inheritdoc cref="IResultFactory{TSelf}.AcceptType{TOut}"/>
    public static TOut AcceptType<TOut>(IResultTypeVisitor<TOut> visitor) => Argument.IsNotNull(visitor).VisitNoValue();

    /// <summary>Lets a method return the error itself: <c>return OrderErrors.NotFound();</c>.</summary>
    /// <param name="error">The reason the operation failed.</param>
    /// <returns>A failed result carrying <paramref name="error"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
#pragma warning disable CA2225 // Failure is the named alternate, and IResultFactory fixes its name; a second one would only add a choice.
    public static implicit operator Result(Error error) => Failure(error);
#pragma warning restore CA2225

    /// <summary>Gets the error of a failed result.</summary>
    /// <param name="error">The error, or <see langword="null"/> when the operation succeeded.</param>
    /// <returns><see langword="true"/> when the operation failed.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public bool TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;
        return !IsSuccess;
    }

    /// <summary>
    /// Throws the error of a failed result and does nothing for a successful one. Use it in a method that returns no
    /// result, such as a job, a message consumer, or a hosted service, whose retry policy acts on exceptions.
    /// </summary>
    /// <exception cref="ErrorException">The operation failed; the type is the one <see cref="Error.ToException"/> creates.</exception>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public void ThrowIfFailed()
    {
        if (TryGetError(out var error))
        {
            throw error;
        }
    }

    /// <summary>Turns both outcomes into one value.</summary>
    /// <typeparam name="TOut">The type both functions return.</typeparam>
    /// <param name="success">Called when the operation succeeded.</param>
    /// <param name="failure">Called with the error when it failed.</param>
    /// <returns>What the called function returned.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public TOut Match<TOut>(Func<TOut> success, Func<Error, TOut> failure)
    {
        Argument.IsNotNull(success);
        Argument.IsNotNull(failure);

        return TryGetError(out var error) ? failure(error) : success();
    }

    /// <summary>Describes the outcome for logs and test output.</summary>
    /// <returns><c>Success</c>, the error's text, or a note that the result was never assigned.</returns>
    public override string ToString()
    {
        return _state switch
        {
            _SuccessState => nameof(Success),
            _FailureState => $"{_error!.Code}: {_error.Message}",
            _ => "(unassigned result)",
        };
    }

    private byte _GetState()
    {
        return _state != 0
            ? _state
            : throw new InvalidOperationException(
                "The result was never assigned. It is default(Result), which is neither a success nor an error. "
                    + "Return Result.Success or an error."
            );
    }
}
