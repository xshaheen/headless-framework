// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// The one name a message type is sent and consumed under. Declare a <see cref="CommittedTopic{T}"/> or a
/// <see cref="SignalTopic{T}"/>; this base is for the calls that take either.
/// </summary>
/// <remarks>
/// A topic states whether its message commits with the caller's transaction, and nothing about the lane: publishing and
/// enqueueing stay different calls. Declare one topic per message type, in a <c>static readonly</c> field with a constant
/// name, in the project that owns the message type.
/// </remarks>
/// <typeparam name="T">
/// The message type. It must be a class that can be created, because a topic carries exactly this type.
/// </typeparam>
public abstract class Topic<T>
    where T : class
{
    private protected Topic(string name, bool consumedElsewhere)
    {
        MessageContractRules.ValidateMessageName(name, nameof(name));

        if (typeof(T).IsAbstract || typeof(T) == typeof(object))
        {
            throw new InvalidOperationException(
                $"Topic '{name}' cannot carry {typeof(T).FullName ?? typeof(T).Name}, because it is an interface, "
                    + "an abstract class, or object. The message does not record which type was sent, so a consumer could not read it "
                    + "back. Declare one topic for each concrete message type."
            );
        }

        Name = name;
        IsConsumedElsewhere = consumedElsewhere;
    }

    /// <summary>Gets the logical message name, before the host's <c>MessageNamePrefix</c>.</summary>
    public string Name { get; }

    /// <summary>Gets whether another host or service consumes the message.</summary>
    public bool IsConsumedElsewhere { get; }

    internal abstract TopicCapture Capture { get; }

    /// <summary>Returns <see cref="Name"/>.</summary>
    public override string ToString() => Name;

    /// <summary>Refuses a message whose type is derived from <typeparamref name="T"/>.</summary>
    /// <remarks>
    /// The consumer reads the body back as <typeparamref name="T"/>, so what a derived type adds would be lost without an
    /// error on either side.
    /// </remarks>
    internal void EnsureCarries(T? message)
    {
        if (message is not null && message.GetType() != typeof(T))
        {
            throw new ArgumentException(
                $"Topic '{Name}' carries {typeof(T).FullName ?? typeof(T).Name}, but the message is a "
                    + $"{message.GetType().FullName ?? message.GetType().Name}. A consumer would lose what the derived type "
                    + "adds. Declare a topic for the derived type, or send the declared type.",
                nameof(message)
            );
        }
    }
}

/// <summary>Whether the message of a topic commits with the caller's transaction.</summary>
internal enum TopicCapture
{
    /// <summary>Sent on its own, so it can be lost, or announce work that is rolled back.</summary>
    Signal = 0,

    /// <summary>Written through the outbox, so it is sent exactly when the work it belongs to commits.</summary>
    Committed = 1,
}
