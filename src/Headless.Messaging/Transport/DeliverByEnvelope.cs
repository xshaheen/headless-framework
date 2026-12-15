// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.RequestReply;

namespace Headless.Messaging.Transport;

/// <summary>
/// Reads the delivery deadline a publisher stamped from <c>MessageOptions.DeliverWithin</c>. Unlike
/// a request's own deadline, it applies to both lanes and to plain messages, not only requests.
/// </summary>
/// <remarks>
/// A transport whose broker can drop an expired message natively maps <see cref="GetTimeToLive"/> onto the broker's
/// per-message time-to-live; the core checks the deadline again on receipt, so a client that maps nothing still drops
/// an expired message.
/// </remarks>
public static class DeliverByEnvelope
{
    /// <summary>
    /// The instant after which the message is dropped instead of delivered, or <see langword="null"/> when it carries
    /// no readable deadline. An unreadable deadline is ignored rather than treated as expired, so a malformed value
    /// from a foreign publisher cannot silently discard every message carrying it.
    /// </summary>
    /// <param name="headers">The message headers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="headers"/> is <see langword="null"/>.</exception>
    public static DateTimeOffset? GetDeadline(IDictionary<string, string?> headers)
    {
        Argument.IsNotNull(headers);

        if (!headers.TryGetValue(Headers.DeliverBy, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var deadline
        )
            ? deadline
            : null;
    }

    /// <summary>
    /// Whether the message's delivery deadline passed by <paramref name="now"/>, read on this host's clock. Clock skew
    /// between the publishing and receiving hosts shifts the window by the skew.
    /// </summary>
    /// <param name="headers">The message headers.</param>
    /// <param name="now">The current time on this host's clock.</param>
    /// <exception cref="ArgumentNullException"><paramref name="headers"/> is <see langword="null"/>.</exception>
    public static bool IsExpired(IDictionary<string, string?> headers, DateTimeOffset now)
    {
        return GetDeadline(headers) is { } deadline && now >= deadline;
    }

    /// <summary>
    /// The time a broker may keep the message before nobody can use it, for a client that maps it onto a native
    /// per-message time-to-live. It runs to the earlier of the delivery deadline and, for a request, the instant its
    /// caller stops waiting. Returns <see langword="null"/> when the message carries no readable deadline, or when the
    /// earlier deadline already passed: the core drops such a message before or after the send, so the client sets no
    /// time-to-live rather than a zero one.
    /// </summary>
    /// <remarks>
    /// Only a Queue message that names a reply address is a request, so request headers on a Bus message, such as one a
    /// foreign publisher wrote, add no time-to-live.
    /// </remarks>
    /// <param name="lane">The lane the message is sent on.</param>
    /// <param name="headers">The message headers.</param>
    /// <param name="now">The current time on this host's clock.</param>
    /// <exception cref="ArgumentNullException"><paramref name="headers"/> is <see langword="null"/>.</exception>
    public static TimeSpan? GetTimeToLive(MessageLane lane, IDictionary<string, string?> headers, DateTimeOffset now)
    {
        Argument.IsNotNull(headers);

        var deadline = GetDeadline(headers);
        if (RequestEnvelope.IsRequest(lane, headers) && RequestEnvelope.GetDeadline(headers) is { } requestDeadline)
        {
            deadline = deadline is { } deliverBy && deliverBy <= requestDeadline ? deliverBy : requestDeadline;
        }

        return deadline is { } earliest && earliest > now ? earliest - now : null;
    }
}
