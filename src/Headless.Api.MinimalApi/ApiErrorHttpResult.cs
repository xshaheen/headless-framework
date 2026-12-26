// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>Executes an <see cref="Error"/> as its problem-details response.</summary>
/// <remarks>
/// The problem body and the <c>Retry-After</c> and <c>Cache-Control</c> headers are built when the result executes, from
/// the request's <see cref="IProblemDetailsCreator"/>, so code that returns it needs no <see cref="HttpContext"/>.
/// </remarks>
[PublicAPI]
public sealed class ApiErrorHttpResult : IResult, IStatusCodeHttpResult, IResultOutcome
{
    internal ApiErrorHttpResult(Error error)
    {
        Error = error;
    }

    /// <summary>The error the response reports.</summary>
    public Error Error { get; }

    int? IStatusCodeHttpResult.StatusCode => ErrorProblemResponse.GetStatusCode(Error);

    bool IResultOutcome.IsSuccess => false;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = Error;

        return true;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">No <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        return ErrorProblemResponse.ExecuteAsync(httpContext, Error);
    }
}
