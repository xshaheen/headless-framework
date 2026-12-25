// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>Reads a request's form ahead of ASP.NET Core's binding, for the code that changes or checks its values.</summary>
internal static class RequestForm
{
    /// <summary>
    /// Whether the request carries a form that may be read before binding. One that failed the antiforgery check throws
    /// when read, so ASP.NET Core has to answer it.
    /// </summary>
    public static bool IsReadable(HttpContext context) =>
        context.Features.Get<IAntiforgeryValidationFeature>() is not { IsValid: false }
        && context.Request.HasFormContentType;

    /// <summary>
    /// Reads the form, or returns <see langword="null"/> for a malformed or oversized one. That is ASP.NET Core's to
    /// answer: it caches the failed read and turns it into its own 400 when it binds, where throwing here would surface
    /// as a 500.
    /// </summary>
    public static async ValueTask<IFormCollection?> TryReadAsync(HttpContext context)
    {
        try
        {
            return await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>Whether every value of a field is empty or white space.</summary>
    public static bool IsBlank(StringValues values)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(values[index]))
            {
                return false;
            }
        }

        return true;
    }
}
