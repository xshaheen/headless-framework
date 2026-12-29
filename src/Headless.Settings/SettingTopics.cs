// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Settings;

/// <summary>The topics of the change signals Settings publishes, for an application that consumes them.</summary>
public static class SettingTopics
{
    /// <summary>Announces that setting values changed.</summary>
    public static readonly SignalTopic<SettingChangedMessage> Changed = new(
        SettingChangedMessage.MessageName,
        consumedElsewhere: true
    );
}
