// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>
/// Decides which channels are allowed, postponed, or denied for one recipient at dispatch time. Denied channels are
/// written to the send ledger as <see cref="NotificationSendStatus.Denied"/> with their denial reason.
/// </summary>
/// <remarks>
/// The policy runs before the ledger refuses a duplicate, so a repeated dispatch evaluates it again: it must have no
/// side effect that a repeat would double. With <c>NotificationsOptions.RecheckPolicyBeforeSend</c> it also runs
/// before each send attempt, to stop a send whose reason has gone or move it to a later time; see
/// <see cref="NotificationChannelPolicyContext.SendId"/>.
/// </remarks>
public interface INotificationChannelPolicy
{
    /// <summary>Evaluates candidate channels for <paramref name="context"/>.</summary>
    /// <param name="context">The recipient and notification context.</param>
    /// <param name="cancellationToken">Token used to cancel policy evaluation.</param>
    /// <returns>One decision per evaluated channel.</returns>
    ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    );
}

/// <summary>The channel-policy decision for one candidate channel and recipient.</summary>
public sealed record NotificationChannelDecision
{
    private NotificationChannelDecision() { }

    /// <summary>Gets the channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets a value indicating whether delivery on this channel is allowed.</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>Gets the recorded denial reason when <see cref="IsAllowed"/> is <see langword="false"/>.</summary>
    public string? DenialReason { get; init; }

    /// <summary>Gets an optional named sender override (for example a named Email, SMS, or Push sender).</summary>
    public string? SenderName { get; init; }

    /// <summary>
    /// Gets the earliest time the policy lets the send go out, or <see langword="null"/> when it does not postpone it.
    /// </summary>
    public DateTimeOffset? PostponedUntil { get; init; }

    /// <summary>Allows delivery on <paramref name="channel"/>.</summary>
    public static NotificationChannelDecision Allow(string channel, string? senderName = null)
    {
        Argument.IsNotNullOrWhiteSpace(channel);

        return new NotificationChannelDecision
        {
            Channel = channel,
            IsAllowed = true,
            SenderName = senderName,
        };
    }

    /// <summary>
    /// Allows delivery on <paramref name="channel"/>, but not before <paramref name="until"/>, such as the end of the
    /// recipient's quiet hours.
    /// </summary>
    /// <remarks>
    /// The later of <paramref name="until"/> and <see cref="NotificationRequest.SendAt"/> applies, and a time that has
    /// passed postpones nothing. A send postponed to or past its expiration is recorded as
    /// <see cref="NotificationSendStatus.Denied"/> with the reason <c>postponed_past_expiry</c> and is never sent.
    /// </remarks>
    public static NotificationChannelDecision Postpone(string channel, DateTimeOffset until, string? senderName = null)
    {
        Argument.IsNotNullOrWhiteSpace(channel);

        return new NotificationChannelDecision
        {
            Channel = channel,
            IsAllowed = true,
            SenderName = senderName,
            PostponedUntil = until,
        };
    }

    /// <summary>Denies delivery on <paramref name="channel"/> and records <paramref name="reason"/> in the ledger.</summary>
    public static NotificationChannelDecision Deny(string channel, string reason)
    {
        Argument.IsNotNullOrWhiteSpace(channel);
        Argument.IsNotNullOrWhiteSpace(reason);

        return new NotificationChannelDecision
        {
            Channel = channel,
            IsAllowed = false,
            DenialReason = reason,
        };
    }
}

/// <summary>Input context for evaluating which channels should be attempted or denied for one recipient.</summary>
public sealed record NotificationChannelPolicyContext
{
    /// <summary>
    /// Gets the unit of work the dispatch joined, so the policy can read rows the caller wrote but has not committed.
    /// <see langword="null"/> for an autonomous dispatch and for a check before a send.
    /// </summary>
    public IUnitOfWork? UnitOfWork { get; init; }

    /// <summary>
    /// Gets the send-ledger row identifier when the policy runs again before a send, or <see langword="null"/> at
    /// dispatch. At send time <see cref="CandidateChannels"/> holds the one channel being sent,
    /// <see cref="Metadata"/> is absent, and only a denial (or no decision for that channel) or a postponement changes
    /// the outcome.
    /// </summary>
    public Guid? SendId { get; init; }

    /// <summary>
    /// Gets when the send is planned to go out, or <see langword="null"/> when that is now. It is set only at dispatch
    /// for a request with a <see cref="NotificationRequest.SendAt"/> that has not passed, so a policy judges a time
    /// of day with this value, or with the current time when it is <see langword="null"/>.
    /// </summary>
    public DateTimeOffset? SendAt { get; init; }

    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the recipient being evaluated.</summary>
    public required NotificationRecipient Recipient { get; init; }

    /// <summary>Gets the candidate channels requested by the caller, or empty when none were specified explicitly.</summary>
    public required IReadOnlyList<string> CandidateChannels { get; init; }

    /// <summary>Gets a value indicating whether the notification is critical and skips recipient preferences.</summary>
    public required bool IsCritical { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }

    /// <summary>Gets optional request metadata.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
