// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.ClaimCheck;
using Headless.Messaging.ClaimCheck.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Messaging;

/// <summary>Registers the blob claim check for message bodies over a lane's threshold.</summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupMessagingClaimCheck
{
    /// <summary>The <c>resources</c> kind of the claim-check container.</summary>
    public const string ContainerResourceKind = "MessagingClaimCheck";

    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Stores the bodies of lanes that opt in with <c>ClaimCheck(thresholdBytes)</c> in blob storage, binding
        /// <see cref="ClaimCheckOptions"/> from the <see cref="ClaimCheckOptions.SectionPath"/>
        /// (<c>Headless:Messaging:ClaimCheck</c>) configuration section.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        public MessagingSetupBuilder UseClaimCheck()
        {
            return _AddClaimCheckCore(setup, static services =>
                services.Configure<ClaimCheckOptions, ClaimCheckOptionsValidator>(ClaimCheckOptions.SectionPath)
            );
        }

        /// <summary>
        /// Stores the bodies of lanes that opt in with <c>ClaimCheck(thresholdBytes)</c> in blob storage, configured
        /// from a section that holds <see cref="ClaimCheckOptions"/>.
        /// </summary>
        /// <param name="configuration">Configuration containing <see cref="ClaimCheckOptions"/> values.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
        public MessagingSetupBuilder UseClaimCheck(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            return _AddClaimCheckCore(setup, services =>
                services.AddOptions<ClaimCheckOptions, ClaimCheckOptionsValidator>().BindSection(configuration)
            );
        }

        /// <summary>
        /// Stores the bodies of lanes that opt in with <c>ClaimCheck(thresholdBytes)</c> in blob storage.
        /// </summary>
        /// <param name="configure">Action that configures <see cref="ClaimCheckOptions"/>.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UseClaimCheck(Action<ClaimCheckOptions> configure)
        {
            Argument.IsNotNull(configure);
            return _AddClaimCheckCore(setup, services =>
                services.Configure<ClaimCheckOptions, ClaimCheckOptionsValidator>(configure)
            );
        }

        /// <summary>
        /// Stores the bodies of lanes that opt in with <c>ClaimCheck(thresholdBytes)</c> in blob storage, configured
        /// with resolved services.
        /// </summary>
        /// <param name="configure">Action that configures <see cref="ClaimCheckOptions"/> using resolved services.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UseClaimCheck(Action<ClaimCheckOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            return _AddClaimCheckCore(setup, services =>
                services.Configure<ClaimCheckOptions, ClaimCheckOptionsValidator>(configure)
            );
        }
    }

    private static MessagingSetupBuilder _AddClaimCheckCore(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(new ClaimCheckMessagesOptionsExtension(configureOptions));
        return setup;
    }

    /// <summary>Registers the claim check once, however many times <c>UseClaimCheck</c> is called.</summary>
    private sealed class ClaimCheckMessagesOptionsExtension(Action<IServiceCollection> configureOptions)
        : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            configureOptions(services);

            if (services.Any(static descriptor => descriptor.ServiceType == typeof(BlobMessageClaimCheck)))
            {
                return;
            }

            services.TryAddSingleton(TimeProvider.System);
            services.AddHeadlessGuidGenerator();
            services.AddSingleton<ClaimCheckReplayWindow>();
            services.AddSingleton<BlobMessageClaimCheck>();
            services.AddSingleton<IMessageClaimCheck>(static sp => sp.GetRequiredService<BlobMessageClaimCheck>());
            services.AddStartupValidator<ClaimCheckStartupValidator>();
            services.AddResourceProvisioner(static sp => new ClaimCheckContainerProvisioner(
                sp,
                sp.GetRequiredService<IOptions<ClaimCheckOptions>>()
            ));
            services.AddHostedService<ClaimCheckCleanupService>();
        }
    }
}
