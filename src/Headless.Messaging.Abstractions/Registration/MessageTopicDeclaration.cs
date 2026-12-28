// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>The one topic of a message type, as a generated module or a message contract declared it.</summary>
/// <param name="MessageType">The message type.</param>
/// <param name="Name">The logical message name.</param>
/// <param name="Capture">Whether the message commits with the caller's transaction.</param>
/// <param name="Source">The field or the call that declared it, for conflict messages.</param>
internal sealed record MessageTopicDeclaration(Type MessageType, string Name, TopicCapture Capture, string Source)
{
    /// <summary>Whether two declarations give the type the same name and the same promise, so they may merge.</summary>
    public bool IsSameTopicAs(MessageTopicDeclaration other)
    {
        return Capture == other.Capture && string.Equals(Name, other.Name, StringComparison.Ordinal);
    }

    /// <summary>Renders the topic the way it is declared, and where.</summary>
    public string Describe() => $"{Describe(MessageType, Name, Capture)} in {Source}";

    /// <summary>Renders a topic the way it is declared.</summary>
    public static string Describe(Type messageType, string name, TopicCapture capture) =>
        $"{capture}Topic<{messageType.Name}>(\"{name}\")";
}
