// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>Runs one <see cref="IExceptionHandler"/> inside the culture the request negotiated.</summary>
/// <remarks>
/// The exception handler middleware runs its handlers after the exception has unwound past request localization,
/// so without this every handler would read the server culture.
/// </remarks>
internal sealed class RequestCultureExceptionHandler(IExceptionHandler inner) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        using var cultureScope = RequestCultureScope.Enter(httpContext);

        return await inner.TryHandleAsync(httpContext, exception, cancellationToken).ConfigureAwait(false);
    }
}
