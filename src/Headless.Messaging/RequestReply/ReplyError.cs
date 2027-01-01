// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging.RequestReply;

/// <summary>The body of an error reply: the <see cref="Error"/> a responder returned.</summary>
/// <param name="Kind">The kind of the error, one of <see cref="Kinds"/>.</param>
/// <param name="Code">The error's code.</param>
/// <param name="Message">The error's message.</param>
/// <param name="Params">The error's structured parameters.</param>
/// <param name="RetryAfter">The wait of a rate-limited or an unavailable error.</param>
/// <param name="Limit">The permits of a rate-limited error.</param>
/// <param name="WindowSeconds">The window of a rate-limited error.</param>
/// <param name="Fields">The broken rules of each field of a validation error.</param>
internal sealed record ReplyError(
    string Kind,
    string Code,
    string Message,
    IReadOnlyDictionary<string, object?>? Params = null,
    TimeSpan? RetryAfter = null,
    int? Limit = null,
    int? WindowSeconds = null,
    IReadOnlyDictionary<string, IReadOnlyList<ReplyError>>? Fields = null
)
{
    // A code is a short stable value and a message one sentence; the bounds stop a forged reply from flooding a log.
    private const int _MaxCodeLength = 256;
    private const int _MaxMessageLength = 1024;

    public static ReplyError From(Error error)
    {
        return error switch
        {
            InvalidRequestError => _Create(Kinds.InvalidRequest, error),
            NotFoundError => _Create(Kinds.NotFound, error),
            UnauthenticatedError => _Create(Kinds.Unauthenticated, error),
            ForbiddenError => _Create(Kinds.Forbidden, error),
            ConflictError => _Create(Kinds.Conflict, error),
            PreconditionFailedError => _Create(Kinds.PreconditionFailed, error),
            RateLimitedError e => _Create(Kinds.RateLimited, e) with
            {
                RetryAfter = e.RetryAfter,
                Limit = e.Limit,
                WindowSeconds = e.WindowSeconds,
            },
            UnavailableError e => _Create(Kinds.Unavailable, e) with { RetryAfter = e.RetryAfter },
            ValidationError e => _Create(Kinds.Validation, e) with
            {
                Fields =
                    e.Errors.Count == 0
                        ? null
                        : e.Errors.ToDictionary(
                            field => field.Key,
                            IReadOnlyList<ReplyError> (field) => [.. field.Value.Select(From)],
                            StringComparer.Ordinal
                        ),
            },
            CustomError => _Create(Kinds.Custom, error),
        };
    }

    /// <summary>Rebuilds the error, or returns <see langword="null"/> when the body does not describe one.</summary>
    /// <remarks>
    /// The body is untrusted wire data that ends up in logs and responses, so the texts are stripped of the characters
    /// that forge or split log lines, and a value an error refuses makes the whole body unreadable.
    /// </remarks>
    public Error? ToError()
    {
        var code = LogSanitizer.Sanitize(Code, _MaxCodeLength);
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var message = LogSanitizer.Sanitize(Message, _MaxMessageLength) ?? string.Empty;
        var parameters = Params?.ToDictionary(
            entry => entry.Key,
            entry => _ReadValue(entry.Value),
            StringComparer.Ordinal
        );

        return Kind switch
        {
            Kinds.InvalidRequest => new InvalidRequestError(code, message) { Params = parameters },
            Kinds.NotFound => new NotFoundError(code, message) { Params = parameters },
            Kinds.Unauthenticated => new UnauthenticatedError(code, message) { Params = parameters },
            Kinds.Forbidden => new ForbiddenError(code, message) { Params = parameters },
            Kinds.Conflict => new ConflictError(code, message) { Params = parameters },
            Kinds.PreconditionFailed => new PreconditionFailedError(code, message) { Params = parameters },
            Kinds.RateLimited when Limit is null or > 0 && WindowSeconds is null or > 0 => new RateLimitedError(
                code,
                message,
                RetryAfter ?? TimeSpan.Zero
            )
            {
                Params = parameters,
                Limit = Limit,
                WindowSeconds = WindowSeconds,
            },
            Kinds.Unavailable => new UnavailableError(code, message) { Params = parameters, RetryAfter = RetryAfter },
            Kinds.Validation when Fields is { Count: > 0 } => _ReadFields(Fields),
            Kinds.Validation => new ValidationError(code, message) { Params = parameters },
            // The caller does not know the responder's own type, so it gets the kind a custom error has over HTTP when
            // the application maps it to no other status.
            Kinds.Custom => new ConflictError(code, message) { Params = parameters },
            _ => null,
        };
    }

    private static ReplyError _Create(string kind, Error error)
    {
        return new ReplyError(kind, error.Code, error.Message, error.Params);
    }

    private static ValidationError? _ReadFields(IReadOnlyDictionary<string, IReadOnlyList<ReplyError>> fields)
    {
        var errors = new Dictionary<string, IReadOnlyList<ValidationError>>(fields.Count, StringComparer.Ordinal);

        foreach (var (field, rules) in fields)
        {
            var read = new List<ValidationError>(rules?.Count ?? 0);

            foreach (var rule in rules ?? [])
            {
                // A rule that has fields of its own is not one a validation error can hold.
                if (rule is not { Fields: null } || rule.ToError() is not ValidationError error)
                {
                    return null;
                }

                read.Add(error);
            }

            if (read.Count == 0)
            {
                return null;
            }

            errors[field] = read;
        }

        return new ValidationError(errors);
    }

    // The caller compares a parameter with the value it knows, so a JSON scalar becomes the .NET value it stands for.
    private static object? _ReadValue(object? value)
    {
        if (value is not JsonElement element)
        {
            return value;
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Number when element.TryGetInt32(out var number) => number,
            JsonValueKind.Number when element.TryGetInt64(out var number) => number,
            JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
            JsonValueKind.Number when element.TryGetDouble(out var number) => number,
            _ => element,
        };
    }

    /// <summary>The kinds on the wire. Both services compare them, so a value never changes.</summary>
    internal static class Kinds
    {
        public const string InvalidRequest = "invalid_request";
        public const string NotFound = "not_found";
        public const string Unauthenticated = "unauthenticated";
        public const string Forbidden = "forbidden";
        public const string Conflict = "conflict";
        public const string PreconditionFailed = "precondition_failed";
        public const string RateLimited = "rate_limited";
        public const string Unavailable = "unavailable";
        public const string Validation = "validation";
        public const string Custom = "custom";
    }
}
