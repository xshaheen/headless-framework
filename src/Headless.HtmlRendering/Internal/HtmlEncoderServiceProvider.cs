// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Wraps a per-render <see cref="IServiceProvider"/> so <c>StaticHtmlRenderer</c> resolves the configured
/// <see cref="HtmlEncoder"/> without mutating the host container's global <see cref="HtmlEncoder"/> registration.
/// </summary>
internal sealed class HtmlEncoderServiceProvider(IServiceProvider inner, HtmlEncoder htmlEncoder)
    : IServiceProvider,
        IKeyedServiceProvider,
        IServiceProviderIsService,
        IServiceProviderIsKeyedService
{
    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(HtmlEncoder))
        {
            return htmlEncoder;
        }

        if (_IsWrapperServiceType(serviceType))
        {
            return this;
        }

        return inner.GetService(serviceType);
    }

    public object? GetKeyedService(Type serviceType, object? serviceKey)
    {
        if (serviceKey is null)
        {
            if (serviceType == typeof(HtmlEncoder))
            {
                return htmlEncoder;
            }

            if (_IsWrapperServiceType(serviceType))
            {
                return this;
            }
        }

        return inner is IKeyedServiceProvider keyed ? keyed.GetKeyedService(serviceType, serviceKey) : null;
    }

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
    {
        if (serviceKey is null)
        {
            if (serviceType == typeof(HtmlEncoder))
            {
                return htmlEncoder;
            }

            if (_IsWrapperServiceType(serviceType))
            {
                return this;
            }
        }

        if (inner is IKeyedServiceProvider keyed)
        {
            return keyed.GetRequiredKeyedService(serviceType, serviceKey);
        }

        throw new InvalidOperationException(
            $"The inner service provider does not implement {nameof(IKeyedServiceProvider)}."
        );
    }

    public bool IsService(Type serviceType)
    {
        if (serviceType == typeof(HtmlEncoder) || _IsWrapperServiceType(serviceType))
        {
            return true;
        }

        return inner.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService isService
            && isService.IsService(serviceType);
    }

    public bool IsKeyedService(Type serviceType, object? serviceKey)
    {
        if (serviceKey is null && (serviceType == typeof(HtmlEncoder) || _IsWrapperServiceType(serviceType)))
        {
            return true;
        }

        return inner.GetService(typeof(IServiceProviderIsKeyedService)) is IServiceProviderIsKeyedService isKeyedService
            && isKeyedService.IsKeyedService(serviceType, serviceKey);
    }

    private static bool _IsWrapperServiceType(Type serviceType) =>
        serviceType == typeof(IServiceProvider)
        || serviceType == typeof(IServiceProviderIsService)
        || serviceType == typeof(IServiceProviderIsKeyedService);
}
