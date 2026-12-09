// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>
/// Adds <c>Accept-Language</c> to the <c>Vary</c> header of every response from the action, from every action of the
/// controller, or from a Minimal API handler, so a shared cache stores one copy per requested language. Apply it to a
/// handler whose body follows the request culture.
/// </summary>
/// <remarks>
/// <para>
/// On an MVC action the name is added when the action's result runs, including a result a filter short-circuited, and
/// is never listed twice: a <c>Vary</c> value the action already set keeps its names and gains <c>Accept-Language</c>
/// once. Problem responses written by the framework carry <c>Accept-Language</c> already.
/// </para>
/// <para>
/// A Minimal API handler gets the behavior of the <see cref="VaryByAcceptLanguageEndpointConventionBuilderExtensions"/>
/// convention under the <c>EnforceEndpointAttributes()</c> convention from <c>Headless.Api.MinimalApi</c>, which
/// <c>MapApiSurface</c> applies to every surface endpoint. For route groups, or every controller at once, use the
/// <c>VaryByAcceptLanguage()</c> convention.
/// </para>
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
