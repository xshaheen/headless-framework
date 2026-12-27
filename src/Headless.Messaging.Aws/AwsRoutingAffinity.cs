// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;

namespace Headless.Messaging.Aws;

internal static class AwsRoutingAffinity
{
    private const int _MaxFifoDeduplicationIdLength = 128;

    internal static readonly MessagingRoutingAffinityMapping Mapping = new(
        AwsMessagingHeaders.MessageGroupId,
        maximumKeyLength: 128,
        printableAsciiOnly: true
    );

    /// <summary>
    /// Returns a FIFO <c>MessageDeduplicationId</c> within AWS's 128-character printable-ASCII (no spaces) limit.
    /// Values already within the limit pass through unchanged; others map to a deterministic SHA-256 token while the
    /// full original <see cref="Headers.MessageId"/> stays in the header bag.
    /// </summary>
    internal static string ResolveFifoDeduplicationId(string messageId)
    {
        if (messageId.Length <= _MaxFifoDeduplicationIdLength && _IsPrintableAsciiWithoutSpaces(messageId))
        {
            return messageId;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(messageId));
        return $"sha256:{Convert.ToHexStringLower(hash)}";
    }

    private static bool _IsPrintableAsciiWithoutSpaces(string value)
    {
        foreach (var ch in value)
        {
            if (ch is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}
