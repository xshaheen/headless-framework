// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Headless.Messaging;

/// <summary>
/// What a generated <c>AppModule</c> calls for the consumers of its project. The setup method of a package whose host
/// chooses the features calls it too, to record the consumers of its module and nothing else. Application code never does.
/// </summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedConsumers
{
    /// <summary>
    /// Records a module, so that messaging registers its consumers, and refuses to start a host that never calls
    /// <c>AddHeadlessMessaging</c>, where they would receive nothing.
    /// </summary>
    /// <typeparam name="TModule">The module, whose own <c>Register</c> adds its consumers to the catalog.</typeparam>
    /// <param name="services">The service collection of the host.</param>
    public static void Record<TModule>(IServiceCollection services)
        where TModule : IMessagingModule
    {
        Argument.IsNotNull(services);

        services.AddMessagingModuleContribution<TModule>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, ConsumersWithoutMessagingCheck<TModule>>()
        );
    }
}
