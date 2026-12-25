// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Headless.Sms;
using Headless.Testing.Tests;

namespace Tests;

public sealed class NotificationPreferenceMergerTests : TestBase
{
    [Fact]
    public void should_merge_three_state_preferences_in_precedence_order()
    {
        var preferences = new NotificationPreferences
        {
            DefaultEnabled = true,
            SystemDefault = new NotificationPreferenceLayer
            {
                Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                {
                    [NotificationChannels.Email] = NotificationPreferenceState.On,
                    [NotificationChannels.Sms] = NotificationPreferenceState.Off,
                },
            },
            UserGlobal = new NotificationPreferenceLayer
            {
                Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                {
                    [NotificationChannels.Email] = NotificationPreferenceState.Off,
                    [NotificationChannels.Sms] = NotificationPreferenceState.On,
                },
            },
            UserNotificationType = new NotificationPreferenceLayer
            {
                Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                {
                    [NotificationChannels.Email] = NotificationPreferenceState.On,
                    [NotificationChannels.Push] = NotificationPreferenceState.Off,
                },
            },
        };

        // UserNotificationType overrides UserGlobal for email -> On
        NotificationPreferenceMerger
            .IsChannelEnabled(NotificationChannels.Email, preferences, isCritical: false)
            .Should()
            .BeTrue();

        // UserNotificationType unset for sms -> falls through to UserGlobal -> On
        NotificationPreferenceMerger
            .IsChannelEnabled(NotificationChannels.Sms, preferences, isCritical: false)
            .Should()
            .BeTrue();

        // UserNotificationType explicitly disables push -> Off
        NotificationPreferenceMerger
            .IsChannelEnabled(NotificationChannels.Push, preferences, isCritical: false)
            .Should()
            .BeFalse();

        // Unknown custom channel has all layers unset -> DefaultEnabled (true)
        NotificationPreferenceMerger.IsChannelEnabled("webhook", preferences, isCritical: false).Should().BeTrue();
    }

    [Fact]
    public void should_skip_user_preferences_when_notification_is_critical()
    {
        var preferences = new NotificationPreferences
        {
            DefaultEnabled = true,
            SystemDefault = new NotificationPreferenceLayer
            {
                Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                {
                    [NotificationChannels.Sms] = NotificationPreferenceState.On,
                },
            },
            UserGlobal = new NotificationPreferenceLayer { Global = NotificationPreferenceState.Off },
            UserNotificationType = new NotificationPreferenceLayer
            {
                Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                {
                    [NotificationChannels.Sms] = NotificationPreferenceState.Off,
                },
            },
        };

        NotificationPreferenceMerger
            .IsChannelEnabled(NotificationChannels.Sms, preferences, isCritical: false)
            .Should()
            .BeFalse();
        NotificationPreferenceMerger
            .IsChannelEnabled(NotificationChannels.Sms, preferences, isCritical: true)
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_deny_only_the_channel_a_preference_disables()
    {
        var prefProvider = Substitute.For<INotificationPreferenceProvider>();
        prefProvider
            .GetPreferencesAsync(Arg.Any<NotificationChannelPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(
                new NotificationPreferences
                {
                    UserGlobal = new NotificationPreferenceLayer
                    {
                        Channels = new Dictionary<string, NotificationPreferenceState>(StringComparer.Ordinal)
                        {
                            [NotificationChannels.Email] = NotificationPreferenceState.Off,
                        },
                    },
                }
            );

        var policy = new DefaultNotificationChannelPolicy(prefProvider);
        var decisions = await policy.EvaluateAsync(
            new NotificationChannelPolicyContext
            {
                EventId = "evt-1",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Recipient = new NotificationRecipient { Kind = "user", Id = "u-1" },
                CandidateChannels = [NotificationChannels.Email, NotificationChannels.Sms, NotificationChannels.Push],
                IsCritical = false,
            },
            AbortToken
        );

        decisions.Should().HaveCount(3);
        decisions
            .Single(d => string.Equals(d.Channel, NotificationChannels.Email, StringComparison.Ordinal))
            .Should()
            .Match<NotificationChannelDecision>(d =>
                !d.IsAllowed
                && string.Equals(
                    d.DenialReason,
                    DefaultNotificationChannelPolicy.PreferenceDisabledReason,
                    StringComparison.Ordinal
                )
            );
        decisions
            .Single(d => string.Equals(d.Channel, NotificationChannels.Sms, StringComparison.Ordinal))
            .IsAllowed.Should()
            .BeTrue();
        decisions
            .Single(d => string.Equals(d.Channel, NotificationChannels.Push, StringComparison.Ordinal))
            .IsAllowed.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_refuse_a_request_that_names_no_channel()
    {
        var policy = new DefaultNotificationChannelPolicy();

        var act = async () =>
            await policy.EvaluateAsync(
                new NotificationChannelPolicyContext
                {
                    EventId = "evt-1",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Recipient = new NotificationRecipient { Kind = "user", Id = "u-1" },
                    CandidateChannels = [],
                    IsCritical = false,
                },
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*names no channel*");
    }
}
