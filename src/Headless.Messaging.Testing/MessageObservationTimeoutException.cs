// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Testing;

/// <summary>
/// Exception thrown when a <see cref="MessageObservationStore"/> wait operation times out.
/// </summary>
[PublicAPI]
public sealed class MessageObservationTimeoutException : TimeoutException
{
    /// <summary>The message type that was expected.</summary>
    public Type ExpectedType { get; }

    /// <summary>The observation type that was waited on.</summary>
    public MessageObservationType ObservationType { get; }

    /// <summary>How long the wait lasted before timing out.</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>Messages that were recorded in the observed collection during the wait.</summary>
    public IReadOnlyList<RecordedMessage> ObservedMessages { get; }

    /// <summary>The persisted storage status that was expected, for storage-settlement waits.</summary>
    public StatusName? ExpectedStatus { get; }

    /// <summary>Storage transitions that were recorded during the wait, for storage-settlement waits.</summary>
    public IReadOnlyList<RecordedStorageTransition> ObservedTransitions { get; }

    /// <summary>Whether a predicate filter was active during the wait.</summary>
    public bool HasPredicate { get; }

    internal MessageObservationTimeoutException(
        Type expectedType,
        MessageObservationType observationType,
        TimeSpan elapsed,
        IReadOnlyList<RecordedMessage> observedMessages,
        bool hasPredicate = false
    )
        : base(_BuildMessage(expectedType, observationType, elapsed, observedMessages, hasPredicate))
    {
        ExpectedType = expectedType;
        ObservationType = observationType;
        Elapsed = elapsed;
        ObservedMessages = observedMessages;
        ObservedTransitions = [];
        HasPredicate = hasPredicate;
    }

    internal MessageObservationTimeoutException(
        Type expectedType,
        MessageObservationType observationType,
        StatusName expectedStatus,
        TimeSpan elapsed,
        IReadOnlyList<RecordedStorageTransition> observedTransitions,
        bool hasPredicate = false
    )
        : base(
            _BuildStorageMessage(
                expectedType,
                observationType,
                expectedStatus,
                elapsed,
                observedTransitions,
                hasPredicate
            )
        )
    {
        ExpectedType = expectedType;
        ObservationType = observationType;
        ExpectedStatus = expectedStatus;
        Elapsed = elapsed;
        ObservedMessages = [];
        ObservedTransitions = observedTransitions;
        HasPredicate = hasPredicate;
    }

    private static string _BuildMessage(
        Type expectedType,
        MessageObservationType observationType,
        TimeSpan elapsed,
        IReadOnlyList<RecordedMessage> observedMessages,
        bool hasPredicate
    )
    {
        var sb = new StringBuilder();

        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Timed out after {elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s waiting for {observationType} of {expectedType.Name}."
        );

        var observationLabel = observationType.ToString().ToLowerInvariant();

        if (observedMessages.Count == 0)
        {
            sb.Append("No messages were ").Append(observationLabel).AppendLine(" during the wait.");
        }
        else
        {
            sb.Append("Messages ")
                .Append(observationLabel)
                .Append(" during the wait (")
                .Append(observedMessages.Count)
                .AppendLine("):");

            foreach (var msg in observedMessages.Take(10))
            {
                sb.Append("  - [")
                    .Append(msg.MessageType.Name)
                    .Append("] id=")
                    .Append(msg.MessageId)
                    .Append(" intent=")
                    .Append(msg.Lane)
                    .Append(" messageName=")
                    .AppendLine(msg.MessageName);
            }
        }

        if (hasPredicate)
        {
            sb.AppendLine(
                "Note: a predicate filter was active — the message type was observed but did not match the predicate."
            );
        }

        return sb.ToString();
    }

    private static string _BuildStorageMessage(
        Type expectedType,
        MessageObservationType observationType,
        StatusName expectedStatus,
        TimeSpan elapsed,
        IReadOnlyList<RecordedStorageTransition> observedTransitions,
        bool hasPredicate
    )
    {
        var sb = new StringBuilder();

        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Timed out after {elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s waiting for {observationType} ({expectedStatus}) of {expectedType.Name}."
        );

        if (observedTransitions.Count == 0)
        {
            sb.Append("No ").Append(observationType).AppendLine(" transitions were recorded during the wait.");
        }
        else
        {
            sb.Append("Observed ")
                .Append(observationType)
                .Append(" transitions during the wait (")
                .Append(observedTransitions.Count)
                .AppendLine("):");

            foreach (var transition in observedTransitions.Take(10))
            {
                sb.Append("  - [")
                    .Append(transition.MessageType.Name)
                    .Append("] id=")
                    .Append(transition.MessageId)
                    .Append(" storageId=")
                    .Append(transition.StorageId)
                    .Append(" status=")
                    .Append(transition.Status)
                    .Append(" terminal=")
                    .Append(transition.IsTerminal)
                    .Append(" lane=")
                    .Append(transition.Lane)
                    .Append(" messageName=")
                    .AppendLine(transition.MessageName);
            }
        }

        if (hasPredicate)
        {
            sb.AppendLine(
                "Note: a predicate or lane filter was active — a matching status transition may have been observed but did not match the filter."
            );
        }

        return sb.ToString();
    }
}
