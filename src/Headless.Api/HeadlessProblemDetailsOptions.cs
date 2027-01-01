// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// Maps an application's own exceptions and error types to problem-details responses, so
/// <see cref="HeadlessApiExceptionHandler"/>, the <c>Result&lt;T&gt;</c> conversions, and the OpenAPI document all give
/// them the same status. Configure it through <c>AddHeadlessProblemDetails(problems =&gt; ...)</c>.
/// </summary>
/// <remarks>
/// <para>
/// A mapped failure answers with the registered status and the shared Headless problem shape. A described exception
/// and a mapped error carry their <see cref="Error"/> in the <c>error</c> extension and its localized
/// message as the <c>detail</c>; an exception's own message never reaches the response.
/// </para>
/// <para>
/// A mapping applies to the registered type and every type derived from it; the most derived registration wins, and
/// registering a type again replaces its mapping. The framework's own failures keep their mappings: registering an
/// exception type the framework already maps, or one derived from it, throws, and so does registering one of the
/// framework's error kinds.
/// </para>
/// </remarks>
public sealed class HeadlessProblemDetailsOptions
{
    private readonly Dictionary<Type, ProblemMapping> _exceptions = [];
    private readonly Dictionary<Type, int> _errors = [];

    /// <summary>
    /// Answers <typeparamref name="TException"/>, and every exception derived from it, with
    /// <paramref name="statusCode"/>.
    /// </summary>
    /// <typeparam name="TException">The exception type to map.</typeparam>
    /// <param name="statusCode">The response status, from 400 to 599.</param>
    /// <param name="describe">
    /// Returns the error the body carries, or <see langword="null"/> for a body with only the standard fields,
    /// which include the default <c>error</c> of a status that has one. Omit it to describe no exception.
    /// </param>
    /// <returns>These options, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is outside 400 to 599.</exception>
    /// <exception cref="InvalidOperationException">The framework already maps <typeparamref name="TException"/>.</exception>
    public HeadlessProblemDetailsOptions MapException<TException>(
        int statusCode,
        Func<TException, Error?>? describe = null
    )
        where TException : Exception
    {
        _EnsureErrorStatus(statusCode);

        var type = typeof(TException);
        if (FrameworkMappedExceptions.IsFrameworkMapped(type))
        {
            throw new InvalidOperationException(
                $"'{type.FullName}' is a failure the framework already maps, so a mapping for it would never apply."
            );
        }

        _exceptions[type] = new ProblemMapping(
            statusCode,
            describe is null ? null : exception => describe((TException)exception)
        );

        return this;
    }

    /// <summary>
    /// Answers <typeparamref name="TError"/>, and every error derived from it, with <paramref name="statusCode"/>
    /// instead of the status of its kind. The body carries the error's code, message, and params.
    /// </summary>
    /// <remarks>
    /// Only the HTTP answer changes. The error still retries, throws, and crosses to another service as its kind, and
    /// keeps the <c>Retry-After</c> and <c>Cache-Control</c> headers its kind writes.
    /// </remarks>
    /// <typeparam name="TError">The application's own error type to map.</typeparam>
    /// <param name="statusCode">The response status, from 400 to 599.</param>
    /// <returns>These options, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is outside 400 to 599.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TError"/> is one of the framework's kinds.</exception>
    public HeadlessProblemDetailsOptions MapError<TError>(int statusCode)
        where TError : Error
    {
        _EnsureErrorStatus(statusCode);

        var type = typeof(TError);
        if (IsFrameworkKind(type))
        {
            throw new InvalidOperationException(
                $"'{type.FullName}' is a kind whose status the framework decides. Derive an error of your own from it and map that type."
            );
        }

        _errors[type] = statusCode;

        return this;
    }

    /// <summary>Every status a mapping answers with, so a document generator can list them on each operation.</summary>
    public IReadOnlySet<int> MappedStatusCodes =>
        _exceptions.Values.Select(x => x.StatusCode).Concat(_errors.Values).ToHashSet();

    internal bool TryGetMapping(Exception exception, out ProblemMapping mapping)
    {
        for (var type = exception.GetType(); type is not null; type = type.BaseType)
        {
            if (_exceptions.TryGetValue(type, out mapping!))
            {
                return true;
            }
        }

        mapping = null!;
        return false;
    }

    /// <summary>
    /// Whether the framework declares <paramref name="type"/>, so its status is fixed. Every other error type is the
    /// application's, which may map it.
    /// </summary>
    internal static bool IsFrameworkKind(Type type) => type.Assembly == typeof(Error).Assembly;

    internal bool TryGetStatusCode(Error error, out int statusCode)
    {
        for (var type = error.GetType(); type is not null; type = type.BaseType)
        {
            if (_errors.TryGetValue(type, out statusCode))
            {
                return true;
            }
        }

        statusCode = 0;
        return false;
    }

    private static void _EnsureErrorStatus(int statusCode)
    {
        Argument.IsInclusiveBetween(statusCode, 400, 599);
    }

    internal sealed record ProblemMapping(int StatusCode, Func<Exception, Error?>? Describe);
}
