// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// The outcome of an operation that can fail for an expected reason: either a value or an <see cref="Error"/>.
/// </summary>
/// <typeparam name="T">The value type. Use <see cref="Result"/> for an operation with nothing to return.</typeparam>
/// <remarks>
/// <para>
/// The type is a C# union of <typeparamref name="T"/> and <see cref="Error"/>, so a method returns either one directly:
/// <c>return order;</c> or <c>return OrderErrors.NotFound();</c>.
/// </para>
/// <para>
/// Read it with a <see langword="switch"/> over the value and the error kinds, or with
/// <see cref="TryGetValue(out T, out Error)"/>. <see cref="GetValueOrThrow"/> throws the error of a failed one.
/// </para>
/// <para>
/// A pattern tests the content, not the result: <c>result is Order</c> asks whether it succeeded, and
/// <c>result is Result&lt;Order&gt;</c> does not compile.
/// </para>
/// <para>
/// <c>default(Result&lt;T&gt;)</c> is neither outcome, and reading its value or error throws
/// <see cref="InvalidOperationException"/>. Equality, <see cref="GetHashCode"/>, and <see cref="ToString"/> do not throw.
/// The type is not a JSON contract: serializing one throws <see cref="NotSupportedException"/>. Convert it to an HTTP
/// response, or serialize the value.
/// </para>
/// </remarks>
[MustUse("return it, check TryGetError, or call GetValueOrThrow()")]
[Union]
[JsonConverter(typeof(ResultJsonConverter))]
[StructLayout(LayoutKind.Auto)]
#pragma warning disable CA1000 // The union members and the failure factory are static members of the closed type by contract.
public readonly record struct Result<T> : Result<T>.IUnionMembers, IResultFactory<Result<T>>
    where T : notnull
{
    private const byte _SuccessState = 1;
    private const byte _FailureState = 2;

    private readonly T? _value;
    private readonly Error? _error;
    private readonly byte _state;

    private Result(T value)
    {
        _value = Argument.IsNotNull(value);
        _state = _SuccessState;
    }

    private Result(Error error)
    {
        _error = Argument.IsNotNull(error);
        _state = _FailureState;
    }

    /// <summary><see langword="true"/> when the operation succeeded.</summary>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public bool IsSuccess => _GetState() == _SuccessState;

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The reason the operation failed.</param>
    /// <returns>A failed result carrying <paramref name="error"/>.</returns>
    public static Result<T> Failure(Error error) => new(error);

    /// <inheritdoc cref="IResultFactory{TSelf}.AcceptType{TOut}"/>
    public static TOut AcceptType<TOut>(IResultTypeVisitor<TOut> visitor) =>
        Argument.IsNotNull(visitor).VisitValue<T>();

    /// <summary>Gets the value of a successful result.</summary>
    /// <param name="value">The value, or the default when the result failed.</param>
    /// <returns><see langword="true"/> when the operation succeeded.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        value = _value;
        return IsSuccess;
    }

    /// <summary>Gets the value of a successful result, or the error of a failed one.</summary>
    /// <param name="value">The value, or the default when the result failed.</param>
    /// <param name="error">The error, or <see langword="null"/> when the operation succeeded.</param>
    /// <returns><see langword="true"/> when the operation succeeded.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public bool TryGetValue([MaybeNullWhen(false)] out T value, [MaybeNullWhen(true)] out Error error)
    {
        value = _value;
        error = _error;
        return IsSuccess;
    }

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
    /// Gets the value of a successful result, or throws the error of a failed one. Use it in a method that returns no
    /// result, such as a job, a message consumer, or a hosted service, whose retry policy acts on exceptions.
    /// </summary>
    /// <returns>The value.</returns>
    /// <exception cref="ErrorException">The operation failed; the type is the one <see cref="Error.ToException"/> creates.</exception>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public T GetValueOrThrow() => TryGetValue(out var value, out var error) ? value : throw error;

    /// <summary>Turns both outcomes into one value.</summary>
    /// <typeparam name="TOut">The type both functions return.</typeparam>
    /// <param name="success">Called with the value when the operation succeeded.</param>
    /// <param name="failure">Called with the error when it failed.</param>
    /// <returns>What the called function returned.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public TOut Match<TOut>(Func<T, TOut> success, Func<Error, TOut> failure)
    {
        Argument.IsNotNull(success);
        Argument.IsNotNull(failure);

        return IsSuccess ? success(_value!) : failure(_error!);
    }

    /// <summary>Converts the value of a successful result and passes a failure through.</summary>
    /// <typeparam name="TOut">The new value type.</typeparam>
    /// <param name="mapper">Called with the value when the operation succeeded.</param>
    /// <returns>A result with the converted value, or with the same error.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    public Result<TOut> Map<TOut>(Func<T, TOut> mapper)
        where TOut : notnull
    {
        Argument.IsNotNull(mapper);

        return IsSuccess ? new Result<TOut>(mapper(_value!)) : new Result<TOut>(_error!);
    }

    /// <summary>Describes the outcome for logs and test output.</summary>
    /// <returns>The value's or the error's text, or a note that the result was never assigned.</returns>
    public override string ToString()
    {
        return _state switch
        {
            _SuccessState => _value!.ToString() ?? string.Empty,
            _FailureState => $"{_error!.Code}: {_error.Message}",
            _ => "(unassigned result)",
        };
    }

    // The declared type is not nullable, so a switch over the cases needs no null arm.
    object IUnionMembers.Value => IsSuccess ? _value! : _error!;

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue([MaybeNullWhen(false)] out T value) => TryGetValue(out value);

    bool IUnionMembers.TryGetValue([MaybeNullWhen(false)] out Error error) => TryGetError(out error);

    private byte _GetState()
    {
        return _state != 0
            ? _state
            : throw new InvalidOperationException(
                "The result was never assigned. It is default(Result<T>), which holds neither a value nor an error."
            );
    }

    /// <summary>
    /// What the C# compiler calls to convert to the union and to match on it. Not meant to be called by application code.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
#pragma warning disable CA1034 // The language looks the members up on a nested type with this exact name.
    public interface IUnionMembers
#pragma warning restore CA1034
    {
        /// <summary>The value or the error.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: the result holds a value or an error, never <see langword="null"/>.</summary>
        bool HasValue { get; }

        /// <summary>Creates a successful result.</summary>
        /// <param name="value">The value.</param>
        /// <returns>The successful result.</returns>
        static Result<T> Create(T value) => new(value);

        /// <summary>Creates a failed result.</summary>
        /// <param name="error">The reason the operation failed.</param>
        /// <returns>The failed result.</returns>
        static Result<T> Create(Error error) => new(error);

        /// <summary>Gets the value of a successful result.</summary>
        /// <param name="value">The value, or the default when the result failed.</param>
        /// <returns><see langword="true"/> when the operation succeeded.</returns>
        bool TryGetValue([MaybeNullWhen(false)] out T value);

        /// <summary>Gets the error of a failed result.</summary>
        /// <param name="error">The error, or <see langword="null"/> when the operation succeeded.</param>
        /// <returns><see langword="true"/> when the operation failed.</returns>
        bool TryGetValue([MaybeNullWhen(false)] out Error error);
    }
}

/// <summary>
/// Refuses to serialize a <see cref="Result"/> or a <see cref="Result{T}"/> with a message that says what to do, instead
/// of the serializer's own error about union cases. Not meant to be used by application code.
/// </summary>
/// <remarks>
/// It is public because the JSON source generator constructs it from the application's own assembly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ResultJsonConverter : JsonConverterFactory
{
    /// <inheritdoc/>
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert == typeof(Result)
            || (typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(Result<>));
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: a result is not a JSON contract.</exception>
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var fix = typeToConvert == typeof(Result) ? "." : ", or serialize the value inside it.";

        throw new NotSupportedException(
            $"'{typeToConvert}' is not a JSON contract. Return it through a Headless endpoint helper or ToHttpResult(){fix}"
        );
    }
}
