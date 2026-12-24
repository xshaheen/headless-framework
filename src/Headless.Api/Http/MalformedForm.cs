// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Recognizes the exception ASP.NET Core's form or multipart reader throws for a form it cannot parse (multipart
/// without a boundary, a malformed section header, a body that ends early), so the request is answered 400 instead of
/// 500.
/// </summary>
/// <remarks>
/// <para>
/// The reader throws a plain <see cref="InvalidDataException"/> whose message can echo text the client sent, so the
/// message cannot identify it. The assembly that threw it can: only that exact type thrown from ASP.NET Core's form
/// reader assemblies counts. An <see cref="InvalidDataException"/> the application throws comes from the application's
/// own assembly and stays its own.
/// </para>
/// <para>
/// The request must itself carry a form content type. Application code can run <c>MultipartReader</c> over another
/// service's response, and a malformed reply there is a server-side failure that must not be answered as the client's
/// 400 or logged only at Debug.
/// </para>
/// <para>
/// A form over its limits is the same type from the same assemblies; <see cref="FormLimitExceeded"/> recognizes it, and
/// this does not, because it means 413.
/// </para>
/// </remarks>
internal static class MalformedForm
{
    /// <summary>
    /// Whether <paramref name="exception"/> is the form reader refusing the form <paramref name="request"/> carries
    /// because it could not parse it.
    /// </summary>
    public static bool Is([NotNullWhen(true)] Exception? exception, HttpRequest request) =>
        exception?.GetType() == typeof(InvalidDataException)
        // FormFeature lives in Microsoft.AspNetCore.Http; FormReader, FormPipeReader, and MultipartReader in
        // Microsoft.AspNetCore.WebUtilities.
        && exception.Source is "Microsoft.AspNetCore.Http" or "Microsoft.AspNetCore.WebUtilities"
        && !FormLimitExceeded.Is(exception)
        // Last, because ASP.NET Core throws from HasFormContentType when the request failed its cross-site or antiforgery
        // check, and the error of such a request is never the form reader's.
        && request.HasFormContentType;
}
