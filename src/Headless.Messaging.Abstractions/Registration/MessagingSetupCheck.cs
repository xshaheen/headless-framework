// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Messaging;

/// <summary>
/// Stops the start of a host that adds modules with consumers and never calls <c>AddHeadlessMessaging</c>, where the
/// consumers would receive nothing and nothing would say so.
/// </summary>
/// <remarks>
/// It validates options instead of running as a hosted service, because every kind of host validates options first: before
/// a hosted service creates a resource, and before a command such as <c>check</c> or <c>deploy</c> runs. It reads the
/// built container, so the order of the module and <c>AddHeadlessMessaging</c> does not matter.
/// </remarks>
internal sealed class MessagingSetupCheck(IServiceProvider services) : IValidateOptions<MessagingSetupRequirement>
{
    public ValidateOptionsResult Validate(string? name, MessagingSetupRequirement options)
    {
        // Only AddHeadlessMessaging registers the subscriber. The probe never builds it, and a container without the probe
        // is not one that skipped the setup.
        if (services.GetService<IServiceProviderIsService>()?.IsService(typeof(IRuntimeSubscriber)) is not false)
        {
            return ValidateOptionsResult.Success;
        }

        var modules = options
            .Modules.Select(static module => module.FullName ?? module.Name)
            .Order(StringComparer.Ordinal);

        return ValidateOptionsResult.Fail(
            $"These modules declare message consumers: {string.Join(", ", modules)}. This host has no messaging setup, so "
                + "they would receive nothing. Call services.AddHeadlessMessaging(...) from the Headless.Messaging package, "
                + "before or after the modules."
        );
    }

    /// <summary>Requires messaging for <typeparamref name="TModule"/>, and adds the check once for every module.</summary>
    public static void Require<TModule>(IServiceCollection services)
        where TModule : IMessagingModule
    {
        services.Configure<MessagingSetupRequirement>(static options => options.Modules.Add(typeof(TModule)));

        if (
            services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IValidateOptions<MessagingSetupRequirement>)
            )
        )
        {
            return;
        }

        services.AddSingleton<IValidateOptions<MessagingSetupRequirement>, MessagingSetupCheck>();
        services.AddOptions<MessagingSetupRequirement>().ValidateOnStart();
    }
}
