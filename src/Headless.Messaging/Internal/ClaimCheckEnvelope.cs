// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;

namespace Headless.Messaging.Internal;

/// <summary>
/// The core's claim-check steps: moving an over-threshold body to the registered <see cref="IMessageClaimCheck"/> on
/// publish, and reading and verifying it back on consume.
/// </summary>
internal static class ClaimCheckEnvelope
{
    // The JSON null literal, not an empty body: some brokers (Amazon SNS) refuse an empty message body.
    private static readonly byte[] _Placeholder = "null"u8.ToArray();

    /// <summary>The body a claimed message carries in place of its real body.</summary>
    public static ReadOnlyMemory<byte> PlaceholderBody => _Placeholder;

    public static bool IsClaimed(IDictionary<string, string?> headers)
    {
        return headers.ContainsKey(Headers.ClaimCheck);
    }

    /// <summary>
    /// Gives a transport built from a claimed origin the placeholder body. A serializer returns an empty body for the
    /// value-less origin a claimed row keeps, so every path that re-serializes that origin passes through here.
    /// </summary>
    public static TransportMessage WithPlaceholder(TransportMessage transport)
    {
        return IsClaimed(transport.Headers) ? new TransportMessage(transport.Headers, _Placeholder) : transport;
    }

    /// <summary>
    /// Claims <paramref name="transport"/>'s body when its lane declared a threshold and the body is longer than it.
    /// </summary>
    /// <returns>
    /// The origin and transport to store and send: unchanged when the body stays inline, otherwise an origin with no
    /// value and a transport with the placeholder body, both sharing the message's header dictionary, which now carries
    /// the claim-check reference.
    /// </returns>
    public static async ValueTask<(Message Origin, TransportMessage Transport)> ClaimAsync(
        IMessageClaimCheck? claimCheck,
        int? thresholdBytes,
        Message message,
        string messageName,
        MessageLane lane,
        DateTimeOffset? notBefore,
        TransportMessage transport,
        CancellationToken cancellationToken
    )
    {
        if (thresholdBytes is not { } threshold || transport.Body.Length <= threshold)
        {
            return (message, transport);
        }

        // Startup refuses a claimed lane without a claim check; this guards a host that skipped the bootstrapper.
        if (claimCheck is null)
        {
            throw new InvalidOperationException(
                $"Message '{messageName}' ({lane}) declares a claim-check threshold, but no {nameof(IMessageClaimCheck)} is registered."
            );
        }

        var body = transport.Body;
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(body.Span));
        var location = await claimCheck
            .StoreAsync(
                new MessageClaimStoreContext
                {
                    MessageName = messageName,
                    Lane = lane,
                    MessageId = message.Headers[Headers.MessageId]!,
                    NotBefore = notBefore,
                },
                body,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(location) || Headers.HasControlCharacter(location))
        {
            throw new InvalidOperationException(
                $"{claimCheck.GetType().Name} returned an empty location, or one with control characters, for message '{messageName}'."
            );
        }

        var headers = message.Headers;
        headers[Headers.ClaimCheck] = new ClaimCheckReference(location, body.Length, sha256).Format();

        return (new Message(headers, value: null), new TransportMessage(headers, _Placeholder));
    }

    /// <summary>Reads and verifies the body of a claimed <paramref name="origin"/>.</summary>
    /// <exception cref="MessageClaimCheckException">The body is missing, does not match the header, or the header is
    /// malformed.</exception>
    /// <exception cref="MessageClaimCheckUnavailableException">No claim check is registered on this host.</exception>
    public static async ValueTask<byte[]> ReadAsync(
        IMessageClaimCheck? claimCheck,
        Message origin,
        CancellationToken cancellationToken
    )
    {
        origin.Headers.TryGetValue(Headers.MessageName, out var messageName);
        origin.Headers.TryGetValue(Headers.ClaimCheck, out var header);
        if (!ClaimCheckReference.TryParse(header, out var reference) || string.IsNullOrEmpty(messageName))
        {
            throw new MessageClaimCheckException(
                $"The claim-check header of message '{messageName}' is malformed, so its body cannot be located."
            );
        }

        if (claimCheck is null)
        {
            throw new MessageClaimCheckUnavailableException(
                $"Message '{messageName}' has a claimed body, but no {nameof(IMessageClaimCheck)} is registered on this host. Register the claim check on every consumer before publishers enable it."
            );
        }

        var body =
            await claimCheck.ReadAsync(messageName, reference.Location, cancellationToken).ConfigureAwait(false)
            ?? throw new MessageClaimCheckException(
                $"The claimed body of message '{messageName}' is missing from '{reference.Location}'. It was deleted, or never stored."
            );

        if (body.LongLength != reference.Length)
        {
            throw new MessageClaimCheckException(
                $"The claimed body of message '{messageName}' at '{reference.Location}' is {body.LongLength} bytes, but the claim-check header records {reference.Length}."
            );
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(body)), reference.Sha256, StringComparison.Ordinal))
        {
            throw new MessageClaimCheckException(
                $"The claimed body of message '{messageName}' at '{reference.Location}' does not match the SHA-256 its claim-check header records."
            );
        }

        return body;
    }
}
