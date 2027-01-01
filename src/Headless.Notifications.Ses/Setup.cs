// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Notifications.Ses;
using Microsoft.Extensions.Configuration;

namespace Headless.Notifications;

/// <summary>Adds Amazon SES delivery callbacks to Headless notifications.</summary>
/// <remarks>
/// Each overload also registers the SES webhook verifier, so do not call <c>AddHeadlessSesWebhooks</c> yourself. The
/// verifier confirms the SNS subscription of a configured topic by itself.
/// </remarks>
public static class SetupNotificationsSes
{
    /// <summary>The provider name of SES callbacks (<c>ses</c>). Map the callback endpoint with it.</summary>
    public const string ProviderName = "ses";

    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Accepts SES events, binding the accepted topics from the <see cref="SesWebhookOptions.SectionPath"/>
        /// (<c>Headless:Emails:AwsSesWebhook</c>) configuration section.
        /// </summary>
        /// <returns>The setup builder.</returns>
        public HeadlessNotificationsSetupBuilder UseSesCallbacks()
        {
            setup.Services.AddHeadlessSesWebhooks();

            return setup.AddWebhookVerifier<SesNotificationWebhookVerifier>();
        }

        /// <summary>Accepts SES events, binding the accepted topics from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">The configuration section that maps to <see cref="SesWebhookOptions"/>.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSesCallbacks(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.Services.AddHeadlessSesWebhooks(configuration);

            return setup.AddWebhookVerifier<SesNotificationWebhookVerifier>();
        }

        /// <summary>Accepts SES events, with the accepted topics set by <paramref name="configure"/>.</summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSesCallbacks(Action<SesWebhookOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.Services.AddHeadlessSesWebhooks(configure);

            return setup.AddWebhookVerifier<SesNotificationWebhookVerifier>();
        }

        /// <summary>
        /// Accepts SES events, with the accepted topics set by <paramref name="configure"/>, which can use application
        /// services.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using DI-resolved services.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSesCallbacks(Action<SesWebhookOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            setup.Services.AddHeadlessSesWebhooks(configure);

            return setup.AddWebhookVerifier<SesNotificationWebhookVerifier>();
        }
    }
}
