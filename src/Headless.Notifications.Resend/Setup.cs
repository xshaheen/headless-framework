// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications.Resend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Notifications;

/// <summary>Adds Resend delivery callbacks to Headless notifications.</summary>
public static class SetupNotificationsResend
{
    /// <summary>The provider name of Resend callbacks (<c>resend</c>). Map the callback endpoint with it.</summary>
    public const string ProviderName = "resend";

    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Accepts Resend events, binding the signing secret from the <see cref="ResendCallbackOptions.SectionPath"/>
        /// (<c>Headless:Emails:ResendWebhook</c>) configuration section.
        /// </summary>
        /// <returns>The setup builder.</returns>
        public HeadlessNotificationsSetupBuilder UseResendCallbacks()
        {
            setup.Services.Configure<ResendCallbackOptions, ResendCallbackOptionsValidator>(
                ResendCallbackOptions.SectionPath
            );

            return _AddCore(setup);
        }

        /// <summary>Accepts Resend events, binding the signing secret from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">The configuration section that maps to <see cref="ResendCallbackOptions"/>.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseResendCallbacks(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.Services.Configure<ResendCallbackOptions, ResendCallbackOptionsValidator>(configuration);

            return _AddCore(setup);
        }

        /// <summary>Accepts Resend events, with the signing secret set by <paramref name="configure"/>.</summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseResendCallbacks(Action<ResendCallbackOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.Services.Configure<ResendCallbackOptions, ResendCallbackOptionsValidator>(configure);

            return _AddCore(setup);
        }

        /// <summary>
        /// Accepts Resend events, with the signing secret set by <paramref name="configure"/>, which can use
        /// application services.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using DI-resolved services.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseResendCallbacks(
            Action<ResendCallbackOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);
            setup.Services.Configure<ResendCallbackOptions, ResendCallbackOptionsValidator>(configure);

            return _AddCore(setup);
        }
    }

    private static HeadlessNotificationsSetupBuilder _AddCore(HeadlessNotificationsSetupBuilder setup)
    {
        setup.Services.TryAddSingleton(TimeProvider.System);

        return setup.AddWebhookVerifier<ResendNotificationWebhookVerifier>();
    }
}
