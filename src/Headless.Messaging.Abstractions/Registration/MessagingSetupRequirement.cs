// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>The options type <see cref="MessagingSetupCheck"/> validates.</summary>
internal sealed class MessagingSetupRequirement
{
    /// <summary>The modules whose consumers receive nothing without <c>AddHeadlessMessaging</c>.</summary>
    public HashSet<Type> Modules { get; } = [];
}
