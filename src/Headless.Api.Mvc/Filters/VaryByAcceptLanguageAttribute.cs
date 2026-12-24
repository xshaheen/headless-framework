// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>
/// Adds <c>Accept-Language</c> to the <c>Vary</c> header of every response from the action, or from every action of
/// the controller, so a shared cache stores one copy per requested language. Apply it to an action whose body follows
/// the request culture.
/// </summary>
/// <remarks>
/// The name is added when the action's result runs, including a result a filter short-circuited, and is never listed
/// twice: a <c>Vary</c> value the action already set keeps its names and gains <c>Accept-Language</c> once. For Minimal
/// API endpoints, route groups, or every controller at once, use the <c>VaryByAcceptLanguage()</c> endpoint convention
/// from <c>Headless.Api</c>. Problem responses written by the framework carry <c>Accept-Language</c> already.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class VaryByAcceptLanguageAttribute : Attribute, IAsyncAlwaysRunResultFilter
{
    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var response = Argument.IsNotNull(context).HttpContext.Response;

        ResponseVary.Append(response, HeaderNames.AcceptLanguage);

        return next();
    }
}
