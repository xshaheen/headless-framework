// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Helpers;

/// <summary>Lets a test decide what a registered transport supports.</summary>
internal static class TransportCapabilityOverrides
{
    /// <summary>
    /// Swaps what the transport named <paramref name="transportName"/> declares, or the default transport when it is
    /// <see langword="null"/>.
    /// </summary>
    public static void Replace(
        IServiceCollection services,
        string? transportName,
        MessagingProviderCapabilities capabilities
    )
    {
        var declared = services
            .Where(descriptor =>
                descriptor.ServiceType == typeof(MessagingProviderCapabilities)
                && Equals(descriptor.ServiceKey, transportName)
                && (
                    descriptor.IsKeyedService
                        ? descriptor.KeyedImplementationInstance
                        : descriptor.ImplementationInstance
                )
                    is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in declared)
        {
            services.Remove(descriptor);
        }

        if (transportName is null)
        {
            services.AddMessagingProviderCapabilities(capabilities);
        }
        else
        {
            services.AddMessagingProviderCapabilities(transportName, capabilities);
        }
    }
}
