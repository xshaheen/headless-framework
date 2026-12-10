// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

internal static class SetupProblemDetailsCreatorCore
{
    /// <summary>
    /// Registers <see cref="IProblemDetailsCreator"/> and every service it needs, for a setup whose request path writes
    /// problems through the creator and must not depend on the host also calling <c>AddHeadlessProblemDetails()</c>:
    /// without it, a rejection the setup owns would surface as a 500 for the missing service.
    /// </summary>
    /// <remarks>
    /// Every registration is a TryAdd, so <c>AddHeadlessProblemDetails()</c> and a consumer's replacement stay
    /// authoritative whether they run before or after this call, and the response body matches the full setup's.
    /// </remarks>
    public static IServiceCollection TryAddHeadlessProblemDetailsCreator(this IServiceCollection services)
    {
        services.TryAddSingleton<IProblemDetailsCreator, ProblemDetailsCreator>();
        services.TryAddSingleton<IErrorDescriptionLocalizer>(NullErrorDescriptionLocalizer.Instance);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        services.AddHttpContextAccessor();
        services.AddOptions();

        return services;
    }
}
