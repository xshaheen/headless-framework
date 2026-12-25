// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications;
using Headless.Notifications.Internal;

namespace Microsoft.AspNetCore.Mvc;

/// <summary>MVC controller helper for receiving notification delivery-status webhooks.</summary>
[PublicAPI]
public static class NotificationCallbackMvcExtensions
{
    extension(ControllerBase controller)
    {
        /// <summary>
        /// Processes the current HTTP request as a delivery-status callback for <paramref name="channel"/> and
        /// <paramref name="provider"/> through <see cref="INotificationCallbackProcessor"/>, using the same bounded
        /// raw-body capture and status-code mapping as <c>MapNotificationCallback</c>.
        /// </summary>
        /// <param name="channel">The channel identifier (for example <see cref="NotificationChannels.Sms"/>).</param>
        /// <param name="provider">The provider identifier (for example <c>twilio</c>).</param>
        /// <param name="callbackToken">
        /// Optional explicit callback token. When blank, the token comes from the route, then from the query parameter
        /// that <c>NotificationsOptions.CallbackTokenQueryParameter</c> names.
        /// </param>
        /// <param name="configure">Optional endpoint options configurator.</param>
        /// <param name="cancellationToken">Token used to cancel processing.</param>
        /// <returns>An <see cref="IActionResult"/> carrying the mapped HTTP status code.</returns>
        public async Task<IActionResult> ProcessNotificationCallbackAsync(
            string channel,
            string provider,
            string? callbackToken = null,
            Action<NotificationCallbackEndpointOptions>? configure = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(controller);
            Argument.IsNotNullOrWhiteSpace(channel);
            Argument.IsNotNullOrWhiteSpace(provider);

            var options = new NotificationCallbackEndpointOptions();
            configure?.Invoke(options);

            var outcome = await NotificationCallbackHttpExecutor
                .ExecuteAsync(
                    controller.HttpContext,
                    fixedChannel: channel,
                    fixedProvider: provider,
                    explicitCallbackToken: callbackToken,
                    options,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new StatusCodeResult(outcome.StatusCode);
        }
    }
}
