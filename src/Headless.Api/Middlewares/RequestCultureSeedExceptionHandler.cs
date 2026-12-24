// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Applies the culture the request negotiated before the other <see cref="IExceptionHandler"/> implementations run,
/// and handles nothing itself.
/// </summary>
/// <remarks>
/// The exception handler middleware runs its handlers after the exception has unwound past request localization, so
/// without this an app's own handler reads the server culture.
/// </remarks>
internal sealed class RequestCultureSeedExceptionHandler : IExceptionHandler
{
    /// <summary>
    /// Registers the handler as the first <see cref="IExceptionHandler"/>, ahead of handlers the app registered
    /// earlier. A second call leaves the existing registration where it is.
    /// </summary>
    public static void Register(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (
                !descriptor.IsKeyedService
                && descriptor.ServiceType == typeof(IExceptionHandler)
                && descriptor.ImplementationType == typeof(RequestCultureSeedExceptionHandler)
            )
            {
                return;
            }
        }

        services.Insert(0, ServiceDescriptor.Singleton<IExceptionHandler, RequestCultureSeedExceptionHandler>());
    }

    // Deliberately not async. The middleware awaits every handler in sequence inside one async method, so a culture
    // set while that method's state machine runs synchronously stays on its execution context for each later handler.
    // When that method returns, the async method builder restores the caller's execution context, culture included,
    // so the request culture never leaks past the exception handler. An async method here would revert the culture
    // on its own return, before the next handler ran.
    public ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        if (httpContext.Features.Get<IRequestCultureFeature>()?.RequestCulture is { } requestCulture)
        {
            CultureInfo.CurrentCulture = requestCulture.Culture;
            CultureInfo.CurrentUICulture = requestCulture.UICulture;
        }

        return ValueTask.FromResult(false);
    }
}
