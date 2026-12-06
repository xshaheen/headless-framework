// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

/// <summary>What an <see cref="ITusUploadAuthorizer"/> decided about a request: allow it, or refuse it.</summary>
[PublicAPI]
public sealed class TusUploadAuthorizationResult
{
    private TusUploadAuthorizationResult(int? statusCode, string? message)
    {
        StatusCode = statusCode;
        Message = message;
    }

    /// <summary>The result that lets the request proceed.</summary>
    public static TusUploadAuthorizationResult Allow { get; } = new(statusCode: null, message: null);

    /// <summary>
    /// Refuses the request with an empty 404 response and <c>Cache-Control: no-store</c>, matching the response
    /// given for an unknown upload.
    /// </summary>
    public static TusUploadAuthorizationResult NotFound { get; } = new(StatusCodes.Status404NotFound, message: null);

    /// <summary>Whether the request may proceed.</summary>
    [MemberNotNullWhen(false, nameof(StatusCode))]
    public bool IsAllowed => StatusCode is null;

    /// <summary>The HTTP status the request is answered with, or <see langword="null"/> when allowed.</summary>
    public int? StatusCode { get; }

    /// <summary>
    /// The optional reason sent to the client as the plain-text body of the response, or <see langword="null"/>
    /// when none is sent.
    /// </summary>
    public string? Message { get; }

    /// <summary>Refuses the request with <paramref name="statusCode"/> and an optional plain-text <paramref name="message"/>.</summary>
    /// <param name="statusCode">The HTTP status of the response, from 400 to 599.</param>
    /// <param name="message">Optional plain-text reason sent as the response body.</param>
    /// <returns>The refusal.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="statusCode"/> is not an error status.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="message"/> is empty or white space. Pass <see langword="null"/> for an empty body.
    /// </exception>
    public static TusUploadAuthorizationResult Failure(int statusCode, string? message = null)
    {
        Argument.IsInclusiveBetween(statusCode, 400, 599);

        if (message is not null)
        {
            Argument.IsNotNullOrWhiteSpace(message);
        }

        return new TusUploadAuthorizationResult(statusCode, message);
    }
}
