// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>
/// Default <see cref="INotificationChannelPolicy"/> combining <see cref="NotificationPreferenceMerger"/> (with
/// <see cref="NotificationRequest.IsCritical"/> bypass) and built-in recipient destination checks.
/// </summary>
/// <remarks>
/// Applications that need custom consent rules, channel matrices, or suppression lists either register an
/// <see cref="INotificationPreferenceProvider"/> or replace this policy via <c>UseChannelPolicy&lt;TPolicy&gt;()</c>.
/// </remarks>
internal sealed class DefaultNotificationChannelPolicy(INotificationPreferenceProvider? preferenceProvider = null)
    : INotificationChannelPolicy
{
    public const string PreferenceDisabledReason = "preference_disabled";
    public const string MissingDestinationReason = "missing_destination";

    public async ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        var candidates = _ResolveCandidates(context);

        if (candidates.Count == 0)
        {
            return [];
        }

        var preferences = preferenceProvider is not null
            ? await preferenceProvider.GetPreferencesAsync(context, cancellationToken).ConfigureAwait(false)
            : NotificationPreferences.Default;

        var decisions = new List<NotificationChannelDecision>(candidates.Count);

        foreach (var channel in candidates)
        {
            if (!NotificationPreferenceMerger.IsChannelEnabled(channel, preferences, context.IsCritical))
            {
                decisions.Add(NotificationChannelDecision.Deny(channel, PreferenceDisabledReason));
                continue;
            }

            if (!_HasBuiltInDestination(channel, context.Recipient))
            {
                decisions.Add(NotificationChannelDecision.Deny(channel, MissingDestinationReason));
                continue;
            }

            decisions.Add(NotificationChannelDecision.Allow(channel));
        }

        return decisions;
    }

    private static List<string> _ResolveCandidates(NotificationChannelPolicyContext context)
    {
        if (context.CandidateChannels.Count > 0)
        {
            return [.. context.CandidateChannels.Distinct(StringComparer.Ordinal)];
        }

        var inferred = new List<string>(3);

        if (!string.IsNullOrWhiteSpace(context.Recipient.Email))
        {
            inferred.Add(NotificationChannels.Email);
        }

        if (context.Recipient.Phone is not null)
        {
            inferred.Add(NotificationChannels.Sms);
        }

        if (!string.IsNullOrWhiteSpace(context.Recipient.PushToken))
        {
            inferred.Add(NotificationChannels.Push);
        }

        return inferred;
    }

    private static bool _HasBuiltInDestination(string channel, NotificationRecipient recipient)
    {
        return channel switch
        {
            NotificationChannels.Email => !string.IsNullOrWhiteSpace(recipient.Email),
            NotificationChannels.Sms => recipient.Phone is not null,
            NotificationChannels.Push => !string.IsNullOrWhiteSpace(recipient.PushToken),
            _ => true,
        };
    }
}
