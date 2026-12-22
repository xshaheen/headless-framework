// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;
using Headless.Checks;
using Headless.Testing.Internal;

namespace Headless.Sms.Testing;

/// <summary>Records SMS sends in memory and returns scripted responses without delivering messages.</summary>
/// <remarks>Each bulk destination counts as a separate attempt, including repeated destinations. The properties dictionary is copied, but its values are shared.</remarks>
[PublicAPI]
public sealed class RecordingSmsSender : ISmsSender, IBulkSmsSender
{
    private readonly SendRecorder<
        SmsRequestDestination,
        SendSingleSmsRequest,
        SendSingleSmsResponse,
        RecordedSmsAttempt
    > _recorder = new(
        static request => [request.Destination],
        static response => response.Success,
        static () => SendSingleSmsResponse.Succeeded(),
        static (request, response) => new RecordedSmsAttempt { Request = request, Response = response }
    );

    /// <summary>Gets a snapshot of all attempts in send order, including refusals.</summary>
    public IReadOnlyList<RecordedSmsAttempt> Attempts => _recorder.Attempts;

    /// <summary>Gets a snapshot of successful attempts in send order.</summary>
    public IReadOnlyList<RecordedSmsAttempt> Accepted => _recorder.Accepted;

    /// <summary>Queues a response for a dial code and local number. Sends succeed by default when the queue is empty.</summary>
    /// <exception cref="ArgumentNullException">The recipient or response is null.</exception>
    public void EnqueueResponse(SmsRequestDestination recipient, SendSingleSmsResponse response)
    {
        Argument.IsNotNull(recipient);
        _recorder.EnqueueResponse(recipient, response);
    }

    /// <summary>Returns the first recorded or future attempt matching the predicate, including refusals.</summary>
    /// <exception cref="ArgumentNullException">The predicate is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled or the recorder was reset.</exception>
    public Task<RecordedSmsAttempt> WaitForAttemptAsync(
        Func<RecordedSmsAttempt, bool> predicate,
        CancellationToken cancellationToken = default
    )
    {
        return _recorder.WaitForAttemptAsync(predicate, cancellationToken);
    }

    /// <summary>Clears attempts, acceptances and queued responses and cancels pending waits.</summary>
    public void Reset() => _recorder.Reset();

    /// <inheritdoc />
    public ValueTask<SendSingleSmsResponse> SendAsync(
        SendSingleSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destination);
        Argument.IsNotNullOrEmpty(request.Text);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SendSingleSmsResponse>(cancellationToken);
        }

        var snapshot = new SendSingleSmsRequest
        {
            Destination = request.Destination,
            MessageId = request.MessageId,
            Text = request.Text,
            Properties = _CopyProperties(request.Properties),
        };
        return _recorder.RecordAsync(snapshot, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<SendBulkSmsResponse> SendBulkAsync(
        SendBulkSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.Destinations);
        Argument.IsNotNullOrEmpty(request.Text);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SendBulkSmsResponse>(cancellationToken);
        }

        var properties = _CopyProperties(request.Properties);
        var messages = request
            .Destinations.Select(destination => new SendSingleSmsRequest
            {
                Destination = Argument.IsNotNull(destination),
                MessageId = request.MessageId,
                Text = request.Text,
                Properties = properties,
            })
            .ToArray();

        var responses = _recorder.TryRecordBatch(messages, cancellationToken);
        if (responses is null)
        {
            return ValueTask.FromCanceled<SendBulkSmsResponse>(cancellationToken);
        }

        var results = messages
            .Select((message, i) => new SmsRecipientResult(message.Destination, responses[i]))
            .ToArray();
        return ValueTask.FromResult(SendBulkSmsResponse.FromResults(results));
    }

    private static ReadOnlyDictionary<string, object>? _CopyProperties(IDictionary<string, object>? properties)
    {
        return properties is null
            ? null
            : new ReadOnlyDictionary<string, object>(
                new Dictionary<string, object>(properties, StringComparer.Ordinal)
            );
    }
}

/// <summary>One SMS attempt and the response returned for it.</summary>
[PublicAPI]
public sealed record RecordedSmsAttempt
{
    /// <summary>Gets the request captured at send time.</summary>
    public required SendSingleSmsRequest Request { get; init; }

    /// <summary>Gets the scripted or default outcome.</summary>
    public required SendSingleSmsResponse Response { get; init; }
}
