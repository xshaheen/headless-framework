// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Transport;

/// <summary>
/// A capability of a per-contract config: the contract lane moves a body longer than <see cref="ThresholdBytes"/> to
/// the registered <see cref="IMessageClaimCheck"/> instead of sending it inline.
/// </summary>
/// <remarks>
/// <para>
/// The core discovers it by a type check on each config attached through
/// <see cref="IMessageProviderConfigBuilder{TMessage}"/>. A lane that carries it fails startup when no
/// <see cref="IMessageClaimCheck"/> is registered, or when the lane also accepts raw payloads, because a raw body has
/// no envelope to carry the reference.
/// </para>
/// <para>
/// <b>Evolution policy:</b> configs implement it. It never gains a member; a new capability arrives as another interface.
/// </para>
/// </remarks>
public interface IMessageClaimCheckContract
{
    /// <summary>
    /// Gets the largest serialized body, in bytes, the lane sends inline. A longer body is claimed; a body of exactly
    /// this length is not.
    /// </summary>
    int ThresholdBytes { get; }
}
