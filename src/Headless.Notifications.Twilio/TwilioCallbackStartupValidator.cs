// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Sms.Twilio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Notifications.Twilio;

/// <summary>
/// Fails the host at start when a Twilio sender cannot verify its callbacks. Without this check every callback gets a
/// 401, and nothing tells an operator why.
/// </summary>
internal sealed class TwilioCallbackStartupValidator(
    IServiceProvider services,
    IEnumerable<TwilioCallbackSender> senders,
    IOptionsMonitor<TwilioSmsOptions> options
) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        foreach (var sender in senders)
        {
            var name = sender.Name;
            var label = name is null ? "default Twilio sender" : $"Twilio sender '{name}'";

            if (TwilioNotificationWebhookVerifier.FindValidator(services, name) is null)
            {
                throw new InvalidOperationException(
                    $"UseTwilioCallbacks needs the {label}, but it is not registered. Add it with UseTwilio in AddHeadlessSms."
                );
            }

            var current = options.Get(name);

            if (string.IsNullOrEmpty(current.AuthToken) || string.IsNullOrWhiteSpace(current.StatusCallbackUrl))
            {
                throw new InvalidOperationException(
                    $"UseTwilioCallbacks cannot verify callbacks of the {label}. Set both AuthToken and StatusCallbackUrl in its TwilioSmsOptions."
                );
            }
        }

        return Task.CompletedTask;
    }
}
