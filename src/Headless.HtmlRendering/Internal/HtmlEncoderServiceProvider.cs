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
        IKeyedServiceProvider
{
    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(HtmlEncoder))
        {
            return htmlEncoder;
        }

        return inner.GetService(serviceType);
    }

    public object? GetKeyedService(Type serviceType, object? serviceKey)
    {
        if (serviceKey is null && serviceType == typeof(HtmlEncoder))
        {
            return htmlEncoder;
        }

        return inner is IKeyedServiceProvider keyed ? keyed.GetKeyedService(serviceType, serviceKey) : null;
    }

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
    {
        if (serviceKey is null && serviceType == typeof(HtmlEncoder))
        {
            return htmlEncoder;
        }

        if (inner is IKeyedServiceProvider keyed)
        {
            return keyed.GetRequiredKeyedService(serviceType, serviceKey);
        }

        throw new InvalidOperationException(
            $"The inner service provider does not implement {nameof(IKeyedServiceProvider)}."
        );
    }
}
