// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Messaging.Internal;

/// <summary>The correlation id that work takes over from the message or job that caused it.</summary>
internal static class InheritedCorrelation
{
    /// <summary>
    /// Returns <paramref name="correlationId"/>, or <see langword="null"/> when no message can carry it: it is blank,
    /// longer than <see cref="CausalScope.IdMaxLength"/>, or contains a control character.
    /// </summary>
    /// <remarks>
    /// Another producer chose the id, not the code that publishes now. Passing on an id that every publish refuses
    /// would fail the handler that inherited it, so that work starts a correlation of its own.
    /// </remarks>
    public static string? Resolve(string? correlationId)
    {
        return
            string.IsNullOrWhiteSpace(correlationId)
            || correlationId.Length > CausalScope.IdMaxLength
            || Headers.HasControlCharacter(correlationId)
            ? null
            : correlationId;
    }
}
