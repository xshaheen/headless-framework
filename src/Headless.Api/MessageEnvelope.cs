// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// API response envelope that carries a single <see cref="MessageDescriptor"/>.
/// Serializes as <c>{ "message": { ... } }</c>. Use for operations that produce no resource ID
/// but must communicate a user-facing outcome (e.g., "Email sent", "Password updated").
/// </summary>
/// <param name="Message">The human-readable status message.</param>
public sealed record MessageEnvelope(MessageDescriptor Message) : IMessageEnvelope
{
    /// <summary>Wraps a <see cref="MessageDescriptor"/> in a <see cref="MessageEnvelope"/>.</summary>
    public static MessageEnvelope FromMessageDescriptor(MessageDescriptor operand)
    {
        return new(operand);
    }

    /// <summary>Implicitly wraps a <see cref="MessageDescriptor"/> in a <see cref="MessageEnvelope"/>.</summary>
    public static implicit operator MessageEnvelope(MessageDescriptor operand) => new(operand);

    /// <summary>
    /// Wraps a plain string message. The string is converted to a
    /// <see cref="MessageDescriptor"/> using the same value for code and description.
    /// </summary>
    [Obsolete(
        "Pass a MessageDescriptor with an explicit machine-readable code or use a generated *Messages catalog method.",
        DiagnosticId = "HEADLESS0001"
    )]
    public static MessageEnvelope FromString(string operand)
    {
        return new(new MessageDescriptor(operand, operand));
    }

    /// <summary>
    /// Implicitly wraps a plain string message. The string is converted to a
    /// <see cref="MessageDescriptor"/> using the same value for code and description.
    /// </summary>
    [Obsolete(
        "Pass a MessageDescriptor with an explicit machine-readable code or use a generated *Messages catalog method.",
        DiagnosticId = "HEADLESS0001"
    )]
    public static implicit operator MessageEnvelope(string operand) => new(new MessageDescriptor(operand, operand));
}

/// <summary>Marker contract for response envelopes that carry a human-readable status message.</summary>
public interface IMessageEnvelope
{
    /// <summary>The human-readable status message descriptor.</summary>
    MessageDescriptor Message { get; }
}
