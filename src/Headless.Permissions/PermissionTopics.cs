// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Permissions;

/// <summary>The topics of the change signals Permissions publishes, for an application that consumes them.</summary>
public static class PermissionTopics
{
    /// <summary>Announces that permission grants changed.</summary>
    public static readonly SignalTopic<PermissionGrantChangedMessage> GrantChanged = new(
        PermissionGrantChangedMessage.MessageName,
        consumedElsewhere: true
    );

    /// <summary>Announces that the stored permission definitions changed.</summary>
    public static readonly SignalTopic<DynamicPermissionDefinitionsChanged> DefinitionsChanged = new(
        DynamicPermissionDefinitionsChanged.MessageName,
        consumedElsewhere: true
    );
}
