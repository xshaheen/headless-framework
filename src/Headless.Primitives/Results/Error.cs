// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// The reason an operation failed, for a failure the caller is expected to handle. The framework's kinds are the ones
/// below; an application adds its own by deriving from <see cref="CustomError"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every method of an error catalog returns one, of the kind the catalog files it under, so the same value can be
/// returned, thrown, or, for a <see cref="ValidationError"/>, used as a validation rule's error.
/// </para>
/// <para>
/// The hierarchy is closed: a <see langword="switch"/> that names every kind and <see cref="CustomError"/> is complete,
/// and the compiler reports the kind it misses.
/// </para>
/// <para>
/// The signature decides how to report it. A method that returns a <see cref="Result{T}"/> returns the error:
/// <c>return OrderErrors.Closed();</c>. Any other method throws it: <c>throw OrderErrors.Closed();</c>. Both answer an
/// HTTP request the same way.
/// </para>
/// <para>
/// An error is immutable, so one instance is safe to share; change a copy with <see langword="with"/>. Two errors are
/// equal when their kind, <see cref="Code"/>, <see cref="Message"/>, and the kind's own members are; <see cref="Params"/>
/// does not count, because the message was built from it.
/// </para>
/// </remarks>
[PublicAPI]
public closed record Error
{
    private static readonly InvalidRequestError _InvalidRequest = new(
        CommonErrorCodes.InvalidRequest,
        "The request is malformed."
    );

    private static readonly UnauthenticatedError _Unauthenticated = new(
        CommonErrorCodes.Unauthenticated,
        "Authentication required."
    );

    private static readonly PreconditionFailedError _PreconditionFailed = new(
        CommonErrorCodes.PreconditionFailed,
        "A precondition the request sent evaluated to false."
    );

    private static readonly UnavailableError _Unavailable = new(
        CommonErrorCodes.Unavailable,
        "The service is temporarily unavailable. Try again later."
    );

    private protected Error(string code, string message, ReadOnlySpan<(string Key, object? Value)> parameters)
    {
        Code = code;
        Message = message;

        if (!parameters.IsEmpty)
        {
            Params = ErrorParams.From(parameters);
        }
    }

    /// <summary>
    /// The machine-readable code clients and logs match on, in the <c>namespace:error_name</c> shape, such as
    /// <c>user:duplicate_email</c>.
    /// </summary>
    public string Code
    {
        get;
        init => field = Argument.IsNotNull(value);
    }

    /// <summary>The human-readable description. Localize it when end users see it.</summary>
    public string Message
    {
        get;
        init => field = Argument.IsNotNull(value);
    }

    /// <summary>
    /// The values the message was built from, or <see langword="null"/> when there are none. A problem response writes
    /// them as <c>"params"</c>, so a client can build its own message.
    /// </summary>
    /// <remarks>
    /// The error keeps a read-only copy. Keys are stored camelCase (<c>MinLength</c> becomes <c>minLength</c>) and
    /// compared case-insensitively.
    /// </remarks>
    public IReadOnlyDictionary<string, object?>? Params
    {
        get;
        init => field = ErrorParams.From(value);
    }

    /// <summary>
    /// Creates the error for a request that could not be read, with the standard <c>g:invalid_request</c> code.
    /// </summary>
    /// <remarks>
    /// Use it at the HTTP boundary. Application code that rejects a value the caller sent uses a
    /// <see cref="ValidationError"/>, which names the field.
    /// </remarks>
    /// <returns>The error, which answers HTTP 400.</returns>
    public static InvalidRequestError InvalidRequest() => _InvalidRequest;

    /// <summary>Creates the error for a request that could not be read.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">What is wrong with the request. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 400.</returns>
    public static InvalidRequestError InvalidRequest(string code, [LocalizationRequired] string message)
    {
        return new InvalidRequestError(code, message);
    }

    /// <summary>Creates the error for something that does not exist, or that the caller may not know exists.</summary>
    /// <param name="code">The machine-readable code, which names what is missing: <c>order:not_found</c>.</param>
    /// <param name="message">
    /// What is missing, without the key it was looked up by. The response shows it to the client.
    /// </param>
    /// <returns>The error, which answers HTTP 404.</returns>
    public static NotFoundError NotFound(string code, [LocalizationRequired] string message)
    {
        return new NotFoundError(code, message);
    }

    /// <summary>Creates a conflict with the standard <c>g:conflict</c> code.</summary>
    /// <param name="message">What conflicts. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    public static ConflictError Conflict([LocalizationRequired] string message)
    {
        return new ConflictError(CommonErrorCodes.Conflict, message);
    }

    /// <summary>Creates a conflict.</summary>
    /// <param name="code">The machine-readable code of the broken rule.</param>
    /// <param name="message">What conflicts. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    public static ConflictError Conflict(string code, [LocalizationRequired] string message)
    {
        return new ConflictError(code, message);
    }

    /// <summary>Creates a validation error from field and message pairs. A repeated field keeps every message.</summary>
    /// <param name="errors">The field names and what is wrong with each.</param>
    /// <returns>The error, which answers HTTP 422.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static ValidationError Validation(params (string Field, string Message)[] errors)
    {
        return ValidationError.FromFields(errors);
    }

    /// <summary>Creates a validation error that reports the broken rules of one field.</summary>
    /// <param name="field">The name of the field in the request.</param>
    /// <param name="errors">The rules it breaks, such as <c>OrderErrors.QuantityTooSmall(1)</c>.</param>
    /// <returns>The error, which answers HTTP 422.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static ValidationError Validation(string field, params ReadOnlySpan<ValidationError> errors)
    {
        Argument.IsNotNull(field);

        return new ValidationError(
            new Dictionary<string, IReadOnlyList<ValidationError>>(1, StringComparer.Ordinal)
            {
                [field] = errors.ToArray(),
            }
        );
    }

    /// <summary>Creates a validation error from the broken rules of each field.</summary>
    /// <param name="errors">The broken rules, keyed by field name.</param>
    /// <returns>The error, which answers HTTP 422.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/>, or the list of one field, is empty.</exception>
    public static ValidationError Validation(IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> errors)
    {
        return new ValidationError(errors);
    }

    /// <summary>Creates the error for a caller who may not do this, with the standard <c>g:forbidden</c> code.</summary>
    /// <param name="message">Why it is not permitted. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 403.</returns>
    public static ForbiddenError Forbidden([LocalizationRequired] string message)
    {
        return new ForbiddenError(CommonErrorCodes.Forbidden, message);
    }

    /// <summary>Creates the error for a caller who may not do this.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">Why it is not permitted. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 403.</returns>
    public static ForbiddenError Forbidden(string code, [LocalizationRequired] string message)
    {
        return new ForbiddenError(code, message);
    }

    /// <summary>
    /// Creates the error for a caller who is not signed in, with the standard <c>g:unauthenticated</c> code.
    /// </summary>
    /// <returns>The error, which answers HTTP 401.</returns>
    public static UnauthenticatedError Unauthenticated() => _Unauthenticated;

    /// <summary>Creates the error for a caller who is not signed in, with a reason.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The reason. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 401.</returns>
    public static UnauthenticatedError Unauthenticated(string code, [LocalizationRequired] string message)
    {
        return new UnauthenticatedError(code, message);
    }

    /// <summary>
    /// Creates the error for a precondition of the request that did not hold, with the standard
    /// <c>g:precondition_failed</c> code.
    /// </summary>
    /// <returns>The error, which answers HTTP 412.</returns>
    public static PreconditionFailedError PreconditionFailed() => _PreconditionFailed;

    /// <summary>Creates the error for a precondition of the request that did not hold, with a reason.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The reason. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 412.</returns>
    public static PreconditionFailedError PreconditionFailed(string code, [LocalizationRequired] string message)
    {
        return new PreconditionFailedError(code, message);
    }

    /// <summary>
    /// Creates the error for a caller who used up a rate or attempt budget, with the standard <c>g:rate_limited</c>
    /// code.
    /// </summary>
    /// <param name="retryAfter">How long the caller must wait before the budget reopens.</param>
    /// <returns>The error, which answers HTTP 429 with <c>Retry-After</c>.</returns>
    public static RateLimitedError RateLimited(TimeSpan retryAfter)
    {
        return new RateLimitedError(CommonErrorCodes.RateLimited, RateLimitedError.StandardMessage, retryAfter);
    }

    /// <summary>Creates the error for a caller who used up a rate or attempt budget.</summary>
    /// <param name="code">The machine-readable code, which names the budget that ran out.</param>
    /// <param name="message">Which budget ran out. The response shows it to the client.</param>
    /// <param name="retryAfter">How long the caller must wait before the budget reopens.</param>
    /// <returns>The error, which answers HTTP 429 with <c>Retry-After</c>.</returns>
    public static RateLimitedError RateLimited(string code, [LocalizationRequired] string message, TimeSpan retryAfter)
    {
        return new RateLimitedError(code, message, retryAfter);
    }

    /// <summary>
    /// Creates the error for a dependency that cannot answer now, with the standard <c>g:unavailable</c> code. Add a
    /// known wait with <c>Error.Unavailable() with { RetryAfter = delay }</c>.
    /// </summary>
    /// <returns>The error, which answers HTTP 503.</returns>
    public static UnavailableError Unavailable() => _Unavailable;

    /// <summary>Creates the error for a dependency that cannot answer now.</summary>
    /// <param name="code">The machine-readable code, which names what is unavailable.</param>
    /// <param name="message">What is unavailable. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 503.</returns>
    public static UnavailableError Unavailable(string code, [LocalizationRequired] string message)
    {
        return new UnavailableError(code, message);
    }

    /// <summary>Lets <see langword="throw"/> take an error directly: <c>throw OrderErrors.NotFound();</c>.</summary>
    /// <param name="error">The error to throw.</param>
    /// <returns>The exception <see cref="ToException"/> creates.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static implicit operator Exception(Error error) => Argument.IsNotNull(error).ToException();

    /// <summary>
    /// Creates the exception that carries this error: the type named after its kind, such as
    /// <see cref="ConflictException"/>, or <see cref="ErrorException"/> for a <see cref="CustomError"/>.
    /// </summary>
    /// <remarks>
    /// Call it to throw with a cause: <c>throw OrderErrors.Closed().ToException(exception);</c>. Override it on a
    /// <see cref="CustomError"/> to throw a type of your own.
    /// </remarks>
    /// <param name="innerException">The exception that caused this failure, if any.</param>
    /// <param name="message">
    /// The text for the logs, which never reaches a response, or <see langword="null"/> for this error's code and message.
    /// </param>
    /// <returns>A new exception; the caller throws it.</returns>
    public virtual ErrorException ToException(Exception? innerException = null, string? message = null)
    {
        return new ErrorException(this, message, innerException);
    }

    /// <summary>
    /// Finds the error with the given code: this one, or the first broken rule with the code when this is a
    /// <see cref="ValidationError"/> that reports fields.
    /// </summary>
    /// <param name="code">The code to find, compared by ordinal.</param>
    /// <returns>The error, or <see langword="null"/> when none has the code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> is <see langword="null"/>.</exception>
    public Error? Find(string code)
    {
        Argument.IsNotNull(code);

        return this is ValidationError { Errors: { Count: > 0 } fields }
                ? fields.Values.SelectMany(rules => rules).FirstOrDefault(hasCode)
            : hasCode(this) ? this
            : null;

        bool hasCode(Error error) => string.Equals(error.Code, code, StringComparison.Ordinal);
    }

    /// <summary>Compares the kind, the code, and the message. A kind with members of its own compares them too.</summary>
    /// <param name="other">The error to compare with.</param>
    /// <returns><see langword="true"/> when both are the same kind of error with the same code and message.</returns>
    public virtual bool Equals(Error? other) =>
        ReferenceEquals(this, other)
        || (
            other is not null
            && EqualityContract == other.EqualityContract
            && string.Equals(Code, other.Code, StringComparison.Ordinal)
            && string.Equals(Message, other.Message, StringComparison.Ordinal)
        );

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(EqualityContract, Code, Message);
}

/// <summary>
/// The base of an application's own errors, and the only place the closed <see cref="Error"/> hierarchy is open.
/// </summary>
/// <remarks>
/// <para>
/// Derive from it only for a status no kind has, or for members the application reads back. Any other error is an entry
/// in an error catalog.
/// </para>
/// <para>
/// Over HTTP a custom error answers 409 unless the application maps its type to another status through the problem
/// details options. The response carries its code, message, and <see cref="Error.Params"/>, and never the members a
/// derived type adds.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed record CardDeclinedError(string DeclineReason)
///     : CustomError(BillingErrors.Codes.CardDeclined, "The card was declined.", ("reason", DeclineReason));
/// </code>
/// </example>
[PublicAPI]
public abstract record CustomError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">What went wrong. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    protected CustomError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }
}

/// <summary>
/// The request itself could not be read: a missing or malformed body, or a header or parameter that does not parse. Maps
/// to HTTP 400.
/// </summary>
/// <remarks>
/// A framework or transport failure. A value that was read and breaks a rule is a <see cref="ValidationError"/>, which
/// names the field.
/// </remarks>
[PublicAPI]
public sealed record InvalidRequestError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public InvalidRequestError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override InvalidRequestException ToException(Exception? innerException = null, string? message = null)
    {
        return new InvalidRequestException(this, message, innerException);
    }
}

/// <summary>
/// What the request names does not exist, or belongs to a tenant or person the caller may not see. Maps to HTTP 404.
/// </summary>
/// <remarks>
/// The code and message say what was missing and never the key it was looked up by. Put the key in the log text instead:
/// <c>throw OrderErrors.NotFound().ToException(message: $"No order {id}.");</c>.
/// </remarks>
[PublicAPI]
public sealed record NotFoundError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public NotFoundError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override NotFoundException ToException(Exception? innerException = null, string? message = null)
    {
        return new NotFoundException(this, message, innerException);
    }
}

/// <summary>The caller is not signed in. Maps to HTTP 401.</summary>
[PublicAPI]
public sealed record UnauthenticatedError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public UnauthenticatedError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override UnauthenticatedException ToException(Exception? innerException = null, string? message = null)
    {
        return new UnauthenticatedException(this, message, innerException);
    }
}

/// <summary>The signed-in caller lacks a permission. Maps to HTTP 403.</summary>
/// <remarks>
/// It tells the caller that the record exists, so a record of another tenant or person is a <see cref="NotFoundError"/>.
/// </remarks>
[PublicAPI]
public sealed record ForbiddenError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public ForbiddenError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override ForbiddenException ToException(Exception? innerException = null, string? message = null)
    {
        return new ForbiddenException(this, message, innerException);
    }
}

/// <summary>
/// The operation conflicts with the current state or a business rule. It names one broken rule; input that breaks several
/// is a <see cref="ValidationError"/>. Maps to HTTP 409.
/// </summary>
[PublicAPI]
public sealed record ConflictError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public ConflictError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override ConflictException ToException(Exception? innerException = null, string? message = null)
    {
        return new ConflictException(this, message, innerException);
    }
}

/// <summary>
/// A precondition the request sent evaluated to false (for example a stale <c>If-Match</c> tag or
/// <c>If-None-Match: *</c> on an existing resource). Maps to HTTP 412.
/// </summary>
[PublicAPI]
public sealed record PreconditionFailedError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public PreconditionFailedError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <inheritdoc/>
    public override PreconditionFailedException ToException(Exception? innerException = null, string? message = null)
    {
        return new PreconditionFailedException(this, message, innerException);
    }
}

/// <summary>
/// The caller spent a rate or attempt budget and must wait before trying again. Maps to HTTP 429 with a
/// <c>Retry-After</c> header.
/// </summary>
[PublicAPI]
public sealed record RateLimitedError : Error
{
    internal const string StandardMessage = "Too many requests. Try again later.";

    /// <summary>Initializes the error with its code, its message, and the wait.</summary>
    /// <param name="code">The machine-readable code, which names the budget that ran out.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="retryAfter">How long the caller must wait before the budget reopens.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public RateLimitedError(
        string code,
        [LocalizationRequired] string message,
        TimeSpan retryAfter,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>How long the caller must wait before the budget reopens.</summary>
    public TimeSpan RetryAfter { get; init; }

    /// <summary>The permits allowed in each window, when the caller should know it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int? Limit
    {
        get;
        init => field = Argument.IsPositive(value);
    }

    /// <summary>The length of the window in whole seconds, when the caller should know it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int? WindowSeconds
    {
        get;
        init => field = Argument.IsPositive(value);
    }

    /// <inheritdoc/>
    public override RateLimitedException ToException(Exception? innerException = null, string? message = null)
    {
        return new RateLimitedException(this, message, innerException);
    }
}

/// <summary>
/// A dependency the request needs cannot answer now, so the same request can succeed once it recovers. Maps to HTTP 503
/// with <c>Cache-Control: no-store</c>.
/// </summary>
[PublicAPI]
public sealed record UnavailableError : Error
{
    /// <summary>Initializes the error with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public UnavailableError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <summary>How long to wait, when the recovery time is known. The response writes it as <c>Retry-After</c>.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <inheritdoc/>
    public override UnavailableException ToException(Exception? innerException = null, string? message = null)
    {
        return new UnavailableException(this, message, innerException);
    }
}

/// <summary>
/// Input that breaks a rule. Maps to HTTP 422. It is either one broken rule, with its own code and message, or the answer
/// to a request: the broken rules of each field, in <see cref="Errors"/>.
/// </summary>
/// <remarks>
/// A validation catalog entry is one rule. Pass it to a validator with <c>WithError</c>, or name its field to return it:
/// <c>return Error.Validation("quantity", OrderErrors.QuantityTooSmall(1));</c>. A rule returned without a field is
/// written under the empty field name, so a client cannot place it, and the analyzer reports <c>HF3007</c>.
/// </remarks>
[PublicAPI]
public sealed record ValidationError : Error
{
    /// <summary>Initializes one broken rule with its code, its message, and the values the message was built from.</summary>
    /// <param name="code">The machine-readable code.</param>
    /// <param name="message">The human-readable message. The response shows it to the client.</param>
    /// <param name="parameters">The values the message was built from, which the response writes as <c>"params"</c>.</param>
    public ValidationError(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : base(code, message, parameters) { }

    /// <summary>Initializes the answer to a request from the broken rules of each field.</summary>
    /// <param name="errors">The broken rules, keyed by field name.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="errors"/>, or the list of one field, is empty, or an item reports fields itself.
    /// </exception>
    public ValidationError(IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> errors)
        : base(CommonErrorCodes.ValidationFailed, "One or more validation errors occurred.", [])
    {
        Errors = Argument
            .IsNotNullOrEmpty(errors)
            .ToDictionary(field => field.Key, field => _CopyRules(field.Value), StringComparer.Ordinal);
    }

    /// <summary>The broken rules of each field, keyed by field name. Empty when this error is one rule.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> Errors { get; } =
        ReadOnlyDictionary<string, IReadOnlyList<ValidationError>>.Empty;

    /// <summary>The messages of each field, keyed by field name. Empty when this error is one rule.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> FieldErrors =>
        Errors.ToDictionary(
            entry => entry.Key,
            IReadOnlyList<string> (entry) => [.. entry.Value.Select(rule => rule.Message)],
            StringComparer.Ordinal
        );

    /// <inheritdoc/>
    public override ValidationFailedException ToException(Exception? innerException = null, string? message = null)
    {
        return new ValidationFailedException(this, message, innerException);
    }

    /// <summary>Builds a <see cref="ValidationError"/> from field and message pairs. A repeated field keeps every message.</summary>
    /// <param name="errors">The field names and what is wrong with each.</param>
    /// <returns>An error whose <see cref="Errors"/> groups the messages by field.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static ValidationError FromFields(params (string Field, string Message)[] errors)
    {
        return new ValidationError(
            Argument
                .IsNotNullOrEmpty(errors)
                .GroupBy(error => error.Field, StringComparer.Ordinal)
                .ToDictionary(
                    field => field.Key,
                    IReadOnlyList<ValidationError> (field) =>
                        [
                            .. field.Select(error => new ValidationError(
                                CommonErrorCodes.ValidationFailed,
                                error.Message
                            )),
                        ],
                    StringComparer.Ordinal
                )
        );
    }

    /// <summary>Compares the code, the message, and the broken rules of each field in order.</summary>
    /// <param name="other">The validation error to compare with.</param>
    /// <returns><see langword="true"/> when both report the same rules for the same fields.</returns>
    public bool Equals(ValidationError? other) =>
        base.Equals(other)
        && Errors.Count == other.Errors.Count
        && Errors.All(field => other.Errors.TryGetValue(field.Key, out var rules) && field.Value.SequenceEqual(rules));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(base.GetHashCode());

        foreach (var (field, rules) in Errors.OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            hash.Add(field, StringComparer.Ordinal);

            foreach (var rule in rules)
            {
                hash.Add(rule);
            }
        }

        return hash.ToHashCode();
    }

    private static IReadOnlyList<ValidationError> _CopyRules(IReadOnlyList<ValidationError> rules)
    {
        Argument.IsNotNullOrEmpty(rules);
        Argument.HasNoNulls(rules);

        // A response has one level of fields, so the fields of a nested set would be lost.
        return rules.Any(rule => rule.Errors.Count > 0)
            ? throw new ArgumentException(
                "A field takes broken rules, and one of these errors reports fields itself. Add its fields to this error instead.",
                nameof(rules)
            )
            : [.. rules];
    }
}
