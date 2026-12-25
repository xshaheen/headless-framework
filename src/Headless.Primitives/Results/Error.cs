// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// The reason an operation failed, for a failure the caller is expected to handle. The framework's kinds are the ones
/// below; an application adds its own by deriving from <see cref="CustomError"/>.
/// </summary>
/// <remarks>
/// <para>
/// The hierarchy is closed: a <see langword="switch"/> that names every kind and <see cref="CustomError"/> is complete,
/// and the compiler reports the kind it misses.
/// </para>
/// <para>
/// The signature decides how to report it. A method that returns a <see cref="Result{T}"/> returns the error:
/// <c>return Error.Conflict(...)</c>. Any other method throws it: <c>throw Error.Conflict(...)</c>. Both answer an HTTP
/// request the same way.
/// </para>
/// </remarks>
[PublicAPI]
public closed record Error
{
    /// <summary>
    /// The machine-readable code clients and logs match on, in the <c>namespace:error_name</c> shape, such as
    /// <c>user:duplicate_email</c>.
    /// </summary>
    public abstract string Code { get; }

    /// <summary>The human-readable description. Localize it when end users see it.</summary>
    public abstract string Message { get; }

    /// <summary>Structured data about the error, or <see langword="null"/> when there is none.</summary>
    public virtual IReadOnlyDictionary<string, object?>? Metadata => null;

    /// <summary>Creates the error for an entity that does not exist.</summary>
    /// <param name="entity">The logical name of the entity.</param>
    /// <param name="key">The key it was looked up by, written with the invariant culture.</param>
    /// <returns>The error, which answers HTTP 404.</returns>
    public static NotFoundError NotFound(string entity, object key)
    {
        Argument.IsNotNull(key);

        // A primitive over a number implements IConvertible but not IFormattable, and its ToString() uses the current
        // culture.
        var text = key switch
        {
            IFormattable formattable => formattable.ToString(format: null, CultureInfo.InvariantCulture),
            IConvertible convertible => convertible.ToString(CultureInfo.InvariantCulture),
            _ => key.ToString() ?? string.Empty,
        };

        return new NotFoundError { Entity = entity, Key = text };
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

    /// <summary>Creates a conflict from one descriptor.</summary>
    /// <param name="descriptor">The broken rule.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    public static ConflictError Conflict(ErrorDescriptor descriptor) => new(descriptor);

    /// <summary>Creates a conflict that lists every broken rule.</summary>
    /// <param name="descriptors">The broken rules.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    /// <exception cref="ArgumentException"><paramref name="descriptors"/> is empty or contains a <see langword="null"/> item.</exception>
    public static ConflictError Conflict(params IReadOnlyCollection<ErrorDescriptor> descriptors) => new(descriptors);

    /// <summary>Creates a validation error from field and message pairs. A repeated field keeps every message.</summary>
    /// <param name="errors">The field names and what is wrong with each.</param>
    /// <returns>The error, which answers HTTP 422.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static ValidationError Validation(params (string Field, string Message)[] errors)
    {
        return ValidationError.FromFields(errors);
    }

    /// <summary>Creates a validation error from descriptors keyed by field name.</summary>
    /// <param name="errors">The descriptors of each field.</param>
    /// <returns>The error, which answers HTTP 422.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/>, or the list of one field, is empty.</exception>
    public static ValidationError Validation(IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors)
    {
        return new ValidationError { Errors = errors };
    }

    /// <summary>Creates the error for a caller who may not do this, with the standard <c>g:forbidden</c> code.</summary>
    /// <param name="message">Why it is not permitted. The response shows it to the client.</param>
    /// <returns>The error, which answers HTTP 403.</returns>
    public static ForbiddenError Forbidden([LocalizationRequired] string message)
    {
        return new ForbiddenError(new ErrorDescriptor(CommonErrorCodes.Forbidden, message));
    }

    /// <summary>Creates the error for a caller who may not do this.</summary>
    /// <param name="descriptor">Why it is not permitted.</param>
    /// <returns>The error, which answers HTTP 403.</returns>
    public static ForbiddenError Forbidden(ErrorDescriptor descriptor) => new(descriptor);

    /// <summary>Creates the error for a caller who is not signed in.</summary>
    /// <returns>The error, which answers HTTP 401.</returns>
    public static UnauthorizedError Unauthorized() => UnauthorizedError.Instance;

    /// <summary>Creates the error for a caller who is not signed in, with a reason.</summary>
    /// <param name="message">The reason. The response shows it to the client.</param>
    /// <param name="code">The machine-readable code.</param>
    /// <returns>The error, which answers HTTP 401.</returns>
    public static UnauthorizedError Unauthorized(
        [LocalizationRequired] string message,
        string code = CommonErrorCodes.Unauthorized
    )
    {
        return new UnauthorizedError(new ErrorDescriptor(code, message));
    }

    /// <summary>Creates the error for a caller who is not signed in, with a reason.</summary>
    /// <param name="descriptor">The reason.</param>
    /// <returns>The error, which answers HTTP 401.</returns>
    public static UnauthorizedError Unauthorized(ErrorDescriptor descriptor) => new(descriptor);

    /// <summary>Creates the error for a precondition of the request that did not hold.</summary>
    /// <returns>The error, which answers HTTP 412.</returns>
    public static PreconditionFailedError PreconditionFailed() => PreconditionFailedError.Instance;

    /// <summary>Creates the error for a precondition of the request that did not hold, with a reason.</summary>
    /// <param name="message">The reason. The response shows it to the client.</param>
    /// <param name="code">The machine-readable code.</param>
    /// <returns>The error, which answers HTTP 412.</returns>
    public static PreconditionFailedError PreconditionFailed(
        [LocalizationRequired] string message,
        string code = CommonErrorCodes.PreconditionFailed
    )
    {
        return new PreconditionFailedError(new ErrorDescriptor(code, message));
    }

    /// <summary>Creates the error for a precondition of the request that did not hold, with a reason.</summary>
    /// <param name="descriptor">The reason.</param>
    /// <returns>The error, which answers HTTP 412.</returns>
    public static PreconditionFailedError PreconditionFailed(ErrorDescriptor descriptor) => new(descriptor);

    /// <summary>Creates the error for a caller who used up a rate or attempt budget.</summary>
    /// <param name="retryAfter">How long the caller must wait before the budget reopens.</param>
    /// <param name="descriptor">The budget that ran out, or <see langword="null"/> for the standard body.</param>
    /// <param name="limit">The permits allowed in each window, when the caller should know it.</param>
    /// <param name="windowSeconds">The window length in whole seconds, when the caller should know it.</param>
    /// <returns>The error, which answers HTTP 429 with <c>Retry-After</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> or <paramref name="windowSeconds"/> is supplied and not positive.</exception>
    public static TooManyRequestsError TooManyRequests(
        TimeSpan retryAfter,
        ErrorDescriptor? descriptor = null,
        int? limit = null,
        int? windowSeconds = null
    )
    {
        return new TooManyRequestsError(retryAfter, descriptor, limit, windowSeconds);
    }

    /// <summary>Creates the error for a dependency that cannot answer now.</summary>
    /// <returns>The error, which answers HTTP 503.</returns>
    public static ServiceUnavailableError ServiceUnavailable() => ServiceUnavailableError.Instance;

    /// <summary>Creates the error for a dependency that cannot answer now, with a reason or a wait.</summary>
    /// <param name="descriptor">What is unavailable, or <see langword="null"/> for the standard body.</param>
    /// <param name="retryAfter">How long to wait, when the recovery time is known.</param>
    /// <returns>The error, which answers HTTP 503, with <c>Retry-After</c> when a wait was given.</returns>
    public static ServiceUnavailableError ServiceUnavailable(ErrorDescriptor? descriptor, TimeSpan? retryAfter = null)
    {
        return new ServiceUnavailableError(descriptor, retryAfter);
    }

    /// <summary>Lets <see langword="throw"/> take an error directly: <c>throw Error.NotFound("Order", id);</c>.</summary>
    /// <param name="error">The error to throw.</param>
    /// <returns>The exception <see cref="ToException"/> creates.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static implicit operator Exception(Error error) => Argument.IsNotNull(error).ToException();

    /// <summary>
    /// Creates the exception that carries this error: the type named after its kind, such as
    /// <see cref="ConflictException"/>, or <see cref="ErrorException"/> for a <see cref="CustomError"/>.
    /// </summary>
    /// <remarks>
    /// Call it to throw with a cause: <c>throw Error.Conflict("order:closed", "...").ToException(exception);</c>. Override
    /// it on a <see cref="CustomError"/> to throw a type of your own.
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
    /// Creates a descriptor with <see cref="Code"/>, <see cref="Message"/>, and every <see cref="Metadata"/> entry as a
    /// parameter, which is what the problem response of a <see cref="CustomError"/> carries.
    /// </summary>
    /// <returns>A new descriptor for this error.</returns>
    public ErrorDescriptor ToErrorDescriptor()
    {
        return Metadata is { Count: > 0 } metadata
            ? new ErrorDescriptor(Code, Message, metadata)
            : new ErrorDescriptor(Code, Message);
    }

    /// <summary>
    /// Finds the first descriptor with the given code. An error that carries no descriptor is matched by its own
    /// <see cref="Code"/> and answers with <see cref="ToErrorDescriptor"/>.
    /// </summary>
    /// <param name="code">The code to find, compared by ordinal.</param>
    /// <returns>The descriptor, or <see langword="null"/> when none has the code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> is <see langword="null"/>.</exception>
    public ErrorDescriptor? FindDescriptor(string code)
    {
        Argument.IsNotNull(code);

        return this switch
        {
            ConflictError conflict => find(conflict.Errors),
            ValidationError validation => validation
                .Errors.Values.Select(find)
                .FirstOrDefault(match => match is not null),
            _ when !string.Equals(Code, code, StringComparison.Ordinal) => null,
            ForbiddenError forbidden => forbidden.Descriptor,
            UnauthorizedError { Descriptor: { } descriptor } => descriptor,
            PreconditionFailedError { Descriptor: { } descriptor } => descriptor,
            TooManyRequestsError { Descriptor: { } descriptor } => descriptor,
            ServiceUnavailableError { Descriptor: { } descriptor } => descriptor,
            _ => ToErrorDescriptor(),
        };

        ErrorDescriptor? find(IReadOnlyList<ErrorDescriptor> descriptors)
        {
            return descriptors.FirstOrDefault(descriptor =>
                string.Equals(descriptor.Code, code, StringComparison.Ordinal)
            );
        }
    }
}

/// <summary>
/// The base of an application's own errors, and the only place the closed <see cref="Error"/> hierarchy is open.
/// </summary>
/// <remarks>
/// Over HTTP a custom error answers 409 unless the application maps its type to another status through the problem
/// details options.
/// </remarks>
[PublicAPI]
public abstract record CustomError : Error;

/// <summary>
/// The requested resource was not found.
/// </summary>
[PublicAPI]
public sealed record NotFoundError : Error
{
    /// <summary>The logical name of the entity that could not be found.</summary>
    public required string Entity { get; init; }

    /// <summary>The key or identifier used to look up the entity.</summary>
    public required string Key { get; init; }

    /// <inheritdoc/>
    // Computed (not field-backed): a `field` backing store would participate in the record's
    // auto-generated equality and flip two logically-equal errors to unequal once read. See ValidationError.Metadata.
    public override string Code => $"notfound:{Entity.ToLowerInvariant()}";

    /// <inheritdoc/>
    public override string Message => $"{Entity} with key '{Key}' was not found.";

    /// <inheritdoc/>
    public override NotFoundException ToException(Exception? innerException = null, string? message = null)
    {
        return new NotFoundException(this, message, innerException);
    }

    /// <inheritdoc/>
    public override IReadOnlyDictionary<string, object?> Metadata =>
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["entity"] = Entity, ["key"] = Key };
}

/// <summary>
/// Caller is not authenticated.
/// </summary>
[PublicAPI]
public sealed record UnauthorizedError : Error
{
    /// <summary>
    /// Cached singleton instance for common case.
    /// </summary>
    public static readonly UnauthorizedError Instance = new();

    /// <summary>Initializes the generic unauthorized error without a public descriptor.</summary>
    public UnauthorizedError() { }

    /// <summary>Initializes an unauthorized error carrying a structured descriptor.</summary>
    /// <param name="descriptor">The descriptor exposed in the 401 ProblemDetails response.</param>
    public UnauthorizedError(ErrorDescriptor descriptor)
    {
        Descriptor = Argument.IsNotNull(descriptor);
    }

    /// <summary>The optional descriptor exposed in the 401 ProblemDetails response.</summary>
    public ErrorDescriptor? Descriptor { get; }

    /// <inheritdoc/>
    public override string Code => Descriptor?.Code ?? CommonErrorCodes.Unauthorized;

    /// <inheritdoc/>
    public override string Message => Descriptor?.Description ?? "Authentication required.";

    /// <inheritdoc/>
    public override UnauthorizedException ToException(Exception? innerException = null, string? message = null)
    {
        return new UnauthorizedException(this, message, innerException);
    }

    /// <summary>Determines equality from descriptor presence plus the public code and message.</summary>
    /// <param name="other">The unauthorized error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry the same code and message.</returns>
    public bool Equals(UnauthorizedError? other) =>
        other is not null
        && (Descriptor is null) == (other.Descriptor is null)
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Descriptor is not null, Code, Message);
}

/// <summary>
/// Operation not permitted for current user/context.
/// </summary>
[PublicAPI]
public sealed record ForbiddenError : Error
{
    /// <summary>Initializes a forbidden error carrying a structured descriptor.</summary>
    /// <param name="descriptor">The descriptor exposed in the 403 ProblemDetails response.</param>
    public ForbiddenError(ErrorDescriptor descriptor)
    {
        Descriptor = Argument.IsNotNull(descriptor);
    }

    /// <summary>The descriptor exposed in the 403 ProblemDetails response.</summary>
    public ErrorDescriptor Descriptor { get; }

    /// <summary>The reason the operation is not permitted.</summary>
    public string Reason => Descriptor.Description;

    /// <inheritdoc/>
    public override string Code => Descriptor.Code;

    /// <inheritdoc/>
    public override string Message => Descriptor.Description;

    /// <inheritdoc/>
    public override ForbiddenException ToException(Exception? innerException = null, string? message = null)
    {
        return new ForbiddenException(this, message, innerException);
    }

    /// <summary>Determines equality from the public code and message, independent of descriptor identity.</summary>
    /// <param name="other">The forbidden error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry the same code and message.</returns>
    public bool Equals(ForbiddenError? other) =>
        other is not null
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Code, Message);
}

/// <summary>
/// Business rule conflict (duplicate, invalid state, etc.).
/// </summary>
[PublicAPI]
public sealed record ConflictError : Error
{
    /// <summary>Initializes a conflict from a code and message.</summary>
    /// <param name="code">A machine-readable code describing the conflict.</param>
    /// <param name="message">A human-readable message describing the conflict.</param>
    public ConflictError(string code, string message)
        : this(new ErrorDescriptor(code, message)) { }

    /// <summary>Initializes a conflict from one descriptor.</summary>
    /// <param name="descriptor">The descriptor describing the conflict.</param>
    public ConflictError(ErrorDescriptor descriptor)
    {
        Errors = [Argument.IsNotNull(descriptor)];
    }

    /// <summary>Initializes a conflict from one or more descriptors.</summary>
    /// <param name="errors">The descriptors describing all conflicting conditions.</param>
    /// <exception cref="ArgumentNullException"><paramref name="errors"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty or contains a <see langword="null"/> item.</exception>
    public ConflictError(params IReadOnlyCollection<ErrorDescriptor> errors)
    {
        var checkedErrors = Argument.IsNotNullOrEmpty(errors);
        Argument.HasNoNulls(checkedErrors);
        Errors = [.. checkedErrors];
    }

    /// <summary>The descriptors describing all conflicting conditions.</summary>
    public IReadOnlyList<ErrorDescriptor> Errors { get; }

    /// <inheritdoc/>
    public override string Code => Errors.Count == 1 ? Errors[0].Code : "conflict:multiple_errors";

    /// <inheritdoc/>
    public override string Message => Errors.Count == 1 ? Errors[0].Description : $"{Errors.Count} conflicts occurred.";

    /// <inheritdoc/>
    public override ConflictException ToException(Exception? innerException = null, string? message = null)
    {
        return new ConflictException(this, message, innerException);
    }

    /// <summary>Determines equality from the ordered descriptor codes and messages.</summary>
    /// <param name="other">The conflict error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry equivalent descriptors in the same order.</returns>
    public bool Equals(ConflictError? other) =>
        other is not null && ErrorDescriptorEquality.SequenceEquals(Errors, other.Errors);

    /// <inheritdoc/>
    public override int GetHashCode() => ErrorDescriptorEquality.GetSequenceHashCode(Errors);
}

/// <summary>
/// A precondition the request sent evaluated to false (for example a stale <c>If-Match</c> tag or
/// <c>If-None-Match: *</c> on an existing resource). Maps to HTTP 412 Precondition Failed.
/// </summary>
[PublicAPI]
public sealed record PreconditionFailedError : Error
{
    /// <summary>Cached singleton instance for the standard <c>g:precondition_failed</c> failure.</summary>
    public static readonly PreconditionFailedError Instance = new();

    /// <summary>Initializes the generic precondition-failed error without a custom descriptor.</summary>
    public PreconditionFailedError() { }

    /// <summary>Initializes a precondition-failed error carrying a structured descriptor.</summary>
    /// <param name="descriptor">The descriptor exposed in the 412 ProblemDetails response.</param>
    public PreconditionFailedError(ErrorDescriptor descriptor)
    {
        Descriptor = Argument.IsNotNull(descriptor);
    }

    /// <summary>The optional descriptor exposed in the 412 ProblemDetails response.</summary>
    public ErrorDescriptor? Descriptor { get; }

    /// <inheritdoc/>
    public override string Code => Descriptor?.Code ?? CommonErrorCodes.PreconditionFailed;

    /// <inheritdoc/>
    public override string Message => Descriptor?.Description ?? "A precondition the request sent evaluated to false.";

    /// <inheritdoc/>
    public override PreconditionFailedException ToException(Exception? innerException = null, string? message = null)
    {
        return new PreconditionFailedException(this, message, innerException);
    }

    /// <summary>Determines equality from descriptor presence plus the public code and message.</summary>
    /// <param name="other">The precondition-failed error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry the same code and message.</returns>
    public bool Equals(PreconditionFailedError? other) =>
        other is not null
        && (Descriptor is null) == (other.Descriptor is null)
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Descriptor is not null, Code, Message);
}

/// <summary>
/// The caller spent a rate or attempt budget and must wait before trying again. Maps to HTTP 429 Too Many Requests
/// with a <c>Retry-After</c> header.
/// </summary>
[PublicAPI]
public sealed record TooManyRequestsError : Error
{
    /// <summary>Initializes a too-many-requests error with the wait duration and an optional descriptor.</summary>
    /// <param name="retryAfter">How long the caller must wait before the budget reopens.</param>
    /// <param name="descriptor">Optional descriptor naming the exhausted budget.</param>
    /// <param name="limit">Optional maximum permits allowed per window; must be positive when supplied.</param>
    /// <param name="windowSeconds">Optional window length in whole seconds; must be positive when supplied.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="limit"/> or <paramref name="windowSeconds"/> is supplied and not positive.
    /// </exception>
    public TooManyRequestsError(
        TimeSpan retryAfter,
        ErrorDescriptor? descriptor = null,
        int? limit = null,
        int? windowSeconds = null
    )
    {
        Argument.IsPositive(limit);
        Argument.IsPositive(windowSeconds);

        RetryAfter = retryAfter;
        Descriptor = descriptor;
        Limit = limit;
        WindowSeconds = windowSeconds;
    }

    /// <summary>How long the caller must wait before the budget reopens.</summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>The optional descriptor naming the exhausted budget.</summary>
    public ErrorDescriptor? Descriptor { get; }

    /// <summary>Optional maximum number of permits allowed per window.</summary>
    public int? Limit { get; }

    /// <summary>Optional length of the rate-limit window in whole seconds.</summary>
    public int? WindowSeconds { get; }

    /// <inheritdoc/>
    public override string Code => Descriptor?.Code ?? CommonErrorCodes.RateLimitExceeded;

    /// <inheritdoc/>
    public override string Message => Descriptor?.Description ?? "Too many requests. Try again later.";

    /// <inheritdoc/>
    public override TooManyRequestsException ToException(Exception? innerException = null, string? message = null)
    {
        return new TooManyRequestsException(this, message, innerException);
    }

    /// <summary>Determines equality from retry window, quota metadata, descriptor presence, code, and message.</summary>
    /// <param name="other">The too-many-requests error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry equivalent rate-limit state and descriptor text.</returns>
    public bool Equals(TooManyRequestsError? other) =>
        other is not null
        && RetryAfter == other.RetryAfter
        && Limit == other.Limit
        && WindowSeconds == other.WindowSeconds
        && (Descriptor is null) == (other.Descriptor is null)
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(RetryAfter, Limit, WindowSeconds, Descriptor is not null, Code, Message);
}

/// <summary>
/// A dependency the request needs cannot answer now, so the same request can succeed once it recovers. Maps to
/// HTTP 503 Service Unavailable with <c>Cache-Control: no-store</c>.
/// </summary>
[PublicAPI]
public sealed record ServiceUnavailableError : Error
{
    /// <summary>Cached singleton instance for the generic 503 failure without a descriptor or retry delay.</summary>
    public static readonly ServiceUnavailableError Instance = new();

    /// <summary>Initializes a generic service-unavailable error without a descriptor or retry duration.</summary>
    public ServiceUnavailableError() { }

    /// <summary>Initializes a service-unavailable error carrying a descriptor and optional retry duration.</summary>
    /// <param name="descriptor">Optional descriptor describing the failed capability.</param>
    /// <param name="retryAfter">Optional wait duration when the outage has a known recovery window.</param>
    public ServiceUnavailableError(ErrorDescriptor? descriptor, TimeSpan? retryAfter = null)
    {
        Descriptor = descriptor;
        RetryAfter = retryAfter;
    }

    /// <summary>The optional descriptor exposed in the 503 ProblemDetails response.</summary>
    public ErrorDescriptor? Descriptor { get; }

    /// <summary>Optional wait duration written to <c>Retry-After</c> and <c>retryAfter</c> when known.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <inheritdoc/>
    public override string Code => Descriptor?.Code ?? CommonErrorCodes.ServiceUnavailable;

    /// <inheritdoc/>
    public override string Message =>
        Descriptor?.Description ?? "The service is temporarily unavailable. Try again later.";

    /// <inheritdoc/>
    public override ServiceUnavailableException ToException(Exception? innerException = null, string? message = null)
    {
        return new ServiceUnavailableException(this, message, innerException);
    }

    /// <summary>Determines equality from retry duration, descriptor presence, code, and message.</summary>
    /// <param name="other">The service-unavailable error to compare with.</param>
    /// <returns><see langword="true"/> when both errors carry the same retry delay, code, and message.</returns>
    public bool Equals(ServiceUnavailableError? other) =>
        other is not null
        && RetryAfter == other.RetryAfter
        && (Descriptor is null) == (other.Descriptor is null)
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(RetryAfter, Descriptor is not null, Code, Message);
}

/// <summary>
/// Input validation failed. Contains field-level errors.
/// </summary>
[PublicAPI]
public sealed record ValidationError : Error
{
    /// <summary>The field-level descriptors, keyed by field name.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> Errors
    {
        get;
        init => field = _CopyErrors(value);
    }

    /// <summary>The field-level messages, keyed by field name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> FieldErrors =>
        Errors.ToDictionary(
            pair => pair.Key,
            IReadOnlyList<string> (pair) => pair.Value.Select(error => error.Description).ToList(),
            StringComparer.Ordinal
        );

    /// <inheritdoc/>
    public override string Code => "validation:failed";

    /// <inheritdoc/>
    public override string Message => "One or more validation errors occurred.";

    /// <inheritdoc/>
    public override ValidationFailedException ToException(Exception? innerException = null, string? message = null)
    {
        return new ValidationFailedException(this, message, innerException);
    }

    /// <inheritdoc/>
    // Computed (not field-backed): a `field` backing store would participate in the record's
    // auto-generated equality, so reading it would flip two logically-equal errors to unequal and
    // change GetHashCode mid-lifetime. Build a fresh dictionary on each (cold) read instead.
    public override IReadOnlyDictionary<string, object?> Metadata =>
        Errors.ToDictionary(
            pair => pair.Key,
            object? (pair) => pair.Value.Select(error => error.Description).ToList(),
            StringComparer.Ordinal
        );

    /// <summary>Builds a <see cref="ValidationError"/> from field/error pairs, grouping repeated fields together.</summary>
    /// <param name="errors">The field-error pairs representing the validation issues.</param>
    /// <returns>A <see cref="ValidationError"/> whose <see cref="FieldErrors"/> groups messages by field.</returns>
    public static ValidationError FromFields(params (string Field, string Message)[] errors)
    {
        var grouped = Argument
            .IsNotNullOrEmpty(errors)
            .GroupBy(e => e.Field, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<ErrorDescriptor> (g) =>
                    g.Select(e => new ErrorDescriptor(CommonErrorCodes.ValidationFailed, e.Message)).ToList(),
                StringComparer.Ordinal
            );

        return new ValidationError { Errors = grouped };
    }

    /// <summary>Determines equality from field names and ordered descriptor codes and messages.</summary>
    /// <param name="other">The validation error to compare with.</param>
    /// <returns><see langword="true"/> when both errors contain equivalent field errors.</returns>
    public bool Equals(ValidationError? other) =>
        other is not null && ErrorDescriptorEquality.DictionaryEquals(Errors, other.Errors);

    /// <inheritdoc/>
    public override int GetHashCode() => ErrorDescriptorEquality.GetDictionaryHashCode(Errors);

    private static Dictionary<string, IReadOnlyList<ErrorDescriptor>> _CopyErrors(
        IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors
    )
    {
        var checkedErrors = Argument.IsNotNullOrEmpty(errors);

        return checkedErrors.ToDictionary(
            pair => pair.Key,
            IReadOnlyList<ErrorDescriptor> (pair) => _CopyFieldErrors(pair.Value),
            StringComparer.Ordinal
        );
    }

    private static IReadOnlyList<ErrorDescriptor> _CopyFieldErrors(IReadOnlyList<ErrorDescriptor> errors)
    {
        var checkedErrors = Argument.IsNotNullOrEmpty(errors);
        Argument.HasNoNulls(checkedErrors);
        return [.. checkedErrors];
    }
}

file static class ErrorDescriptorEquality
{
    public static bool SequenceEquals(IReadOnlyList<ErrorDescriptor> left, IReadOnlyList<ErrorDescriptor> right)
    {
        return left.Count == right.Count && left.Zip(right).All(pair => _DescriptorEquals(pair.First, pair.Second));
    }

    public static int GetSequenceHashCode(IReadOnlyList<ErrorDescriptor> errors)
    {
        var hash = new HashCode();

        foreach (var error in errors)
        {
            hash.Add(error.Code, StringComparer.Ordinal);
            hash.Add(error.Description, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public static bool DictionaryEquals(
        IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> left,
        IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> right
    )
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (field, descriptors) in left)
        {
            if (!right.TryGetValue(field, out var otherDescriptors) || !SequenceEquals(descriptors, otherDescriptors))
            {
                return false;
            }
        }

        return true;
    }

    public static int GetDictionaryHashCode(IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors)
    {
        var hash = new HashCode();

        foreach (var (field, descriptors) in errors.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.Add(field, StringComparer.Ordinal);
            hash.Add(GetSequenceHashCode(descriptors));
        }

        return hash.ToHashCode();
    }

    private static bool _DescriptorEquals(ErrorDescriptor left, ErrorDescriptor right)
    {
        return string.Equals(left.Code, right.Code, StringComparison.Ordinal)
            && string.Equals(left.Description, right.Description, StringComparison.Ordinal);
    }
}
