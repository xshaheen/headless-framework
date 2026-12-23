// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Api;

internal static class SetupRequestBinding
{
    /// <summary>
    /// Registers what Headless changes about how routing hands a request to an endpoint, wherever it configures the HTTP
    /// JSON: a Minimal API endpoint judges the content type only after authorization, and Minimal API and MVC bind enums
    /// by the host's <see cref="EnumNaming"/>. The enum binding does nothing on a host without a naming, so the order
    /// against <c>AddHeadlessEnumNaming</c> does not matter.
    /// </summary>
    public static IServiceCollection AddRequestBinding(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, ContentTypeMatcherPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, EnumNamingMatcherPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Transient<IConfigureOptions<MvcOptions>, ConfigureMvcEnumNaming>());

        return services;
    }
}
