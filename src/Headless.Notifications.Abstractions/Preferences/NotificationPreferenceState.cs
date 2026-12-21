// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>Tri-state preference value for a channel or global notification preference.</summary>
[PublicAPI]
public enum NotificationPreferenceState
{
    /// <summary>No explicit preference; falls through to the next lower-precedence layer.</summary>
    Unset = 0,

    /// <summary>Delivery is explicitly enabled.</summary>
    On = 1,

    /// <summary>Delivery is explicitly disabled.</summary>
    Off = 2,
}

/// <summary>One precedence layer of notification channel preferences.</summary>
[PublicAPI]
public sealed record NotificationPreferenceLayer
{
    /// <summary>An empty layer where every channel and the global state are <see cref="NotificationPreferenceState.Unset"/>.</summary>
    public static NotificationPreferenceLayer Empty { get; } = new();

    /// <summary>Gets the global fallback state for this layer when a specific channel is <see cref="NotificationPreferenceState.Unset"/>.</summary>
    public NotificationPreferenceState Global { get; init; } = NotificationPreferenceState.Unset;

    /// <summary>Gets per-channel preference states, keyed by channel identifier (ordinal comparison).</summary>
    public IReadOnlyDictionary<string, NotificationPreferenceState> Channels { get; init; } =
        new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal);
}

/// <summary>Layered notification preferences for one recipient and notification type.</summary>
/// <remarks>
/// Evaluated from most specific to least specific: <see cref="UserNotificationType"/>, then <see cref="UserGlobal"/>,
/// then <see cref="SystemDefault"/>, and finally <see cref="DefaultEnabled"/>. When a notification is marked
/// <see cref="NotificationRequest.IsCritical"/>, both user layers are skipped.
/// </remarks>
[PublicAPI]
public sealed record NotificationPreferences
{
    /// <summary>Default preferences with all layers unset and <see cref="DefaultEnabled"/> set to <see langword="true"/>.</summary>
    public static NotificationPreferences Default { get; } = new();

    /// <summary>Gets the fallback decision when every applicable layer is <see cref="NotificationPreferenceState.Unset"/>.</summary>
    public bool DefaultEnabled { get; init; } = true;

    /// <summary>Gets system or notification-type defaults (lowest precedence).</summary>
    public NotificationPreferenceLayer SystemDefault { get; init; } = NotificationPreferenceLayer.Empty;

    /// <summary>Gets the recipient's global preferences across all notification types.</summary>
    public NotificationPreferenceLayer UserGlobal { get; init; } = NotificationPreferenceLayer.Empty;

    /// <summary>Gets the recipient's preferences for the specific notification type (highest precedence).</summary>
    public NotificationPreferenceLayer UserNotificationType { get; init; } = NotificationPreferenceLayer.Empty;
}

/// <summary>Pure three-state preference merger supporting a critical bypass flag.</summary>
[PublicAPI]
public static class NotificationPreferenceMerger
{
    /// <summary>
    /// Resolves whether <paramref name="channel"/> is enabled for a notification under
    /// <paramref name="preferences"/>.
    /// </summary>
    /// <param name="channel">The channel identifier to evaluate.</param>
    /// <param name="preferences">The layered preferences for this recipient and notification type.</param>
    /// <param name="isCritical">
    /// When <see langword="true"/>, recipient preference layers (<see cref="NotificationPreferences.UserNotificationType"/>
    /// and <see cref="NotificationPreferences.UserGlobal"/>) are skipped.
    /// </param>
    /// <returns><see langword="true"/> when the channel is allowed by preferences; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="preferences"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="channel"/> is <see langword="null"/> or white space.</exception>
    public static bool IsChannelEnabled(string channel, NotificationPreferences preferences, bool isCritical)
    {
        Argument.IsNotNullOrWhiteSpace(channel);
        Argument.IsNotNull(preferences);

        if (!isCritical)
        {
            if (_TryResolveLayer(preferences.UserNotificationType, channel, out var typeDecision))
            {
                return typeDecision;
            }

            if (_TryResolveLayer(preferences.UserGlobal, channel, out var globalDecision))
            {
                return globalDecision;
            }
        }

        if (_TryResolveLayer(preferences.SystemDefault, channel, out var systemDecision))
        {
            return systemDecision;
        }

        return preferences.DefaultEnabled;
    }

    private static bool _TryResolveLayer(NotificationPreferenceLayer layer, string channel, out bool enabled)
    {
        if (
            layer.Channels is not null
            && layer.Channels.TryGetValue(channel, out var channelState)
            && channelState != NotificationPreferenceState.Unset
        )
        {
            enabled = channelState == NotificationPreferenceState.On;
            return true;
        }

        if (layer.Global != NotificationPreferenceState.Unset)
        {
            enabled = layer.Global == NotificationPreferenceState.On;
            return true;
        }

        enabled = false;
        return false;
    }
}

/// <summary>
/// Optional application-supplied provider that supplies layered recipient preferences to the default channel policy.
/// </summary>
[PublicAPI]
public interface INotificationPreferenceProvider
{
    /// <summary>Resolves the layered preferences for the recipient and notification described by <paramref name="context"/>.</summary>
    /// <param name="context">The dispatch context being evaluated.</param>
    /// <param name="cancellationToken">Token used to cancel the lookup.</param>
    /// <returns>The layered preferences for this recipient and notification.</returns>
    ValueTask<NotificationPreferences> GetPreferencesAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    );
}
