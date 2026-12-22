// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Api;

internal static class SetupEnumNamingBinding
{
    /// <summary>
    /// Registers the Minimal API and MVC binding that follow the host's <see cref="EnumNaming"/>, wherever Headless
    /// configures the HTTP JSON that writes it. Both do nothing on a host without one, so the order against
    /// <c>AddHeadlessEnumNaming</c> does not matter.
    /// </summary>
    public static IServiceCollection AddEnumNamingBinding(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, EnumNamingMatcherPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Transient<IConfigureOptions<MvcOptions>, ConfigureMvcEnumNaming>());

        return services;
    }
}
