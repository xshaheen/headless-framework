// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications;
using Headless.Notifications.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Minimal API endpoint helpers for receiving notification delivery-status webhooks.</summary>
[PublicAPI]
public static class NotificationCallbackEndpointRouteBuilderExtensions
{
    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Maps a POST endpoint that routes delivery-status webhooks through
        /// <see cref="INotificationCallbackProcessor"/>, reading channel and provider from route parameters
        /// (<c>{channel}</c> and <c>{provider}</c> by default).
        /// </summary>
        /// <param name="pattern">The route template. Defaults to <c>/webhooks/notifications/{channel}/{provider}</c>.</param>
        /// <param name="configure">Optional callback endpoint options configurator.</param>
        /// <returns>The route handler builder so callers can attach authorization, rate limiting, or metadata.</returns>
        public RouteHandlerBuilder MapNotificationCallback(
            string pattern = "/webhooks/notifications/{channel}/{provider}",
            Action<NotificationCallbackEndpointOptions>? configure = null
        )
        {
            Argument.IsNotNull(endpoints);
            Argument.IsNotNullOrWhiteSpace(pattern);

            var options = new NotificationCallbackEndpointOptions();
            configure?.Invoke(options);

            return endpoints.MapPost(pattern, async (HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var outcome = await NotificationCallbackHttpExecutor
                    .ExecuteAsync(
                        httpContext,
                        fixedChannel: null,
                        fixedProvider: null,
                        explicitCallbackToken: null,
                        options,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return Results.StatusCode(outcome.StatusCode);
            });
        }

        /// <summary>
        /// Maps a POST endpoint bound to a specific <paramref name="channel"/> and <paramref name="provider"/>,
        /// routing incoming delivery-status webhooks through <see cref="INotificationCallbackProcessor"/>.
        /// </summary>
        /// <param name="pattern">The route template (for example <c>/webhooks/twilio/sms</c>).</param>
        /// <param name="channel">The channel identifier handled by this endpoint.</param>
        /// <param name="provider">The provider identifier handled by this endpoint.</param>
        /// <param name="configure">Optional callback endpoint options configurator.</param>
        /// <returns>The route handler builder for chaining endpoint conventions.</returns>
        public RouteHandlerBuilder MapNotificationCallback(
            string pattern,
            string channel,
            string provider,
            Action<NotificationCallbackEndpointOptions>? configure = null
        )
        {
            Argument.IsNotNull(endpoints);
            Argument.IsNotNullOrWhiteSpace(pattern);
            Argument.IsNotNullOrWhiteSpace(channel);
            Argument.IsNotNullOrWhiteSpace(provider);

            var options = new NotificationCallbackEndpointOptions();
            configure?.Invoke(options);

            return endpoints.MapPost(pattern, async (HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var outcome = await NotificationCallbackHttpExecutor
                    .ExecuteAsync(
                        httpContext,
                        fixedChannel: channel,
                        fixedProvider: provider,
                        explicitCallbackToken: null,
                        options,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return Results.StatusCode(outcome.StatusCode);
            });
        }
    }
}
