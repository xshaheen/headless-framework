// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Notifications.Twilio;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Notifications;

/// <summary>Adds Twilio SMS delivery callbacks to Headless notifications.</summary>
/// <remarks>
/// The credentials and the callback URL come from the <c>TwilioSmsOptions</c> of the sender, so there is nothing else to
/// configure. Each sender needs <c>AuthToken</c> and <c>StatusCallbackUrl</c>; the host does not start without them.
/// </remarks>
public static class SetupNotificationsTwilio
{
    /// <summary>The provider name of Twilio callbacks (<c>twilio</c>). Map the callback endpoint with it.</summary>
    public const string ProviderName = "twilio";

    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>Accepts the status callbacks of the default Twilio sender.</summary>
        /// <returns>The setup builder.</returns>
        public HeadlessNotificationsSetupBuilder UseTwilioCallbacks()
        {
            return _AddSender(setup, name: null);
        }

        /// <summary>
        /// Accepts the status callbacks of a named Twilio sender. Call it once for each name; all senders share one
        /// endpoint.
        /// </summary>
        /// <param name="senderName">The name the sender has in <c>AddHeadlessSms</c>.</param>
        /// <returns>The setup builder.</returns>
        /// <exception cref="ArgumentException"><paramref name="senderName"/> is <see langword="null"/> or white space.</exception>
        public HeadlessNotificationsSetupBuilder UseTwilioCallbacks(string senderName)
        {
            return _AddSender(setup, Argument.IsNotNullOrWhiteSpace(senderName));
        }
    }

    private static HeadlessNotificationsSetupBuilder _AddSender(HeadlessNotificationsSetupBuilder setup, string? name)
    {
        setup.Services.AddSingleton(new TwilioCallbackSender(name));
        setup.Services.AddStartupValidator<TwilioCallbackStartupValidator>();

        return setup.AddWebhookVerifier<TwilioNotificationWebhookVerifier>();
    }
}
