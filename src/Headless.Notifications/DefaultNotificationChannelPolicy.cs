// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>
/// Default <see cref="INotificationChannelPolicy"/>: allows each requested channel that
/// <see cref="NotificationPreferenceMerger"/> leaves enabled (with <see cref="NotificationRequest.IsCritical"/> bypass).
/// </summary>
/// <remarks>
/// Applications that need custom consent rules, channel matrices, or suppression lists either register an
/// <see cref="INotificationPreferenceProvider"/> or replace this policy via <c>UseChannelPolicy&lt;TPolicy&gt;()</c>.
/// </remarks>
internal sealed class DefaultNotificationChannelPolicy(INotificationPreferenceProvider? preferenceProvider = null)
    : INotificationChannelPolicy
{
    public const string PreferenceDisabledReason = "preference_disabled";

    public async ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        if (context.CandidateChannels.Count == 0)
        {
            throw new InvalidOperationException(
                $"Notification '{context.NotificationType}' names no channel. Set NotificationRequest.Channels, or "
                    + "choose the channels in a policy registered with UseChannelPolicy<TPolicy>()."
            );
        }

        var candidates = context.CandidateChannels.Distinct(StringComparer.Ordinal).ToArray();
        var preferences = preferenceProvider is not null
            ? await preferenceProvider.GetPreferencesAsync(context, cancellationToken).ConfigureAwait(false)
            : NotificationPreferences.Default;

        var decisions = new List<NotificationChannelDecision>(candidates.Length);

        foreach (var channel in candidates)
        {
            if (!NotificationPreferenceMerger.IsChannelEnabled(channel, preferences, context.IsCritical))
            {
                decisions.Add(NotificationChannelDecision.Deny(channel, PreferenceDisabledReason));
                continue;
            }

            decisions.Add(NotificationChannelDecision.Allow(channel));
        }

        return decisions;
    }
}
