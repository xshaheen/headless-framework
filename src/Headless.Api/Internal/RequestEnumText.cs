// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// What MVC and Minimal API binding share for an enum outside the body: a number never binds, because the JSON body
/// refuses one and an enum's numbers are not a contract a client should depend on, and a refused value answers 400
/// naming it.
/// </summary>
internal static class RequestEnumText
{
    /// <summary>
    /// Whether <paramref name="text"/> carries a number: a part that starts with a digit or a sign. Each comma-separated
    /// part is checked because MVC's enum converter reads a number inside a <c>[Flags]</c> list (<c>Read,2</c> binds
    /// <c>Read, Write</c>), although <c>Enum.TryParse</c> refuses one. Reads the text in place.
    /// </summary>
    public static bool IsNumeric(string text)
    {
        foreach (var range in text.AsSpan().Split(','))
        {
            var part = text.AsSpan()[range].TrimStart();

            if (part.Length > 0 && (char.IsAsciiDigit(part[0]) || part[0] is '-' or '+'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Answers 400 <c>g:invalid_parameter_value</c> naming <paramref name="parameter"/>.</summary>
    public static Task RefuseAsync(HttpContext context, string parameter)
    {
        // A host may configure Headless JSON without the Headless problem details.
        if (context.RequestServices.GetService<IProblemDetailsCreator>() is not { } creator)
        {
            return TypedResults
                .Problem($"The value of '{parameter}' is not valid.", statusCode: StatusCodes.Status400BadRequest)
                .ExecuteAsync(context);
        }

        var error = GeneralErrors.InvalidParameterValue(parameter);

        return TypedResults.Problem(creator.BadRequest(error.Description, error)).ExecuteAsync(context);
    }

    /// <summary>
    /// Whether the request carries a form that may be read before binding. One that failed the antiforgery check throws
    /// when read, so ASP.NET Core has to answer it.
    /// </summary>
    public static bool HasReadableForm(HttpContext context) =>
        context.Features.Get<IAntiforgeryValidationFeature>() is not { IsValid: false }
        && context.Request.HasFormContentType;
}
