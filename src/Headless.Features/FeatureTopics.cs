// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Features;

/// <summary>The topics of the change signals Features publishes, for an application that consumes them.</summary>
public static class FeatureTopics
{
    /// <summary>Announces that feature values changed.</summary>
    public static readonly SignalTopic<FeatureChangedMessage> Changed = new(
        FeatureChangedMessage.MessageName,
        consumedElsewhere: true
    );
}
