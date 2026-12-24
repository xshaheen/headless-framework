// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Collections.Immutable;
using Headless.Checks;
using Headless.Testing.Internal;

namespace Headless.Emails.Testing;

/// <summary>Records email sends in memory and returns scripted responses without delivering messages.</summary>
/// <remarks>Each email consumes one response per distinct address in To, Cc, Bcc order. The first refusal wins, otherwise the first scripted success wins.</remarks>
[PublicAPI]
public sealed class RecordingEmailSender : IEmailSender, IBatchEmailSender
{
    private readonly SendRecorder<
        string,
        SendSingleEmailRequest,
        SendSingleEmailResponse,
        RecordedEmailAttempt
    > _recorder = new(
        static request =>
            request
                .Destination.ToAddresses.Concat(request.Destination.CcAddresses)
                .Concat(request.Destination.BccAddresses)
                .Select(a => a.EmailAddress)
                .Distinct(StringComparer.Ordinal),
        static response => response.Success,
        static () => SendSingleEmailResponse.Succeeded(),
        static (request, response) => new RecordedEmailAttempt { Request = request, Response = response }
    );

    /// <summary>Gets a snapshot of all attempts in send order, including refusals.</summary>
    public IReadOnlyList<RecordedEmailAttempt> Attempts => _recorder.Attempts;

    /// <summary>Gets a snapshot of successful attempts in send order.</summary>
    public IReadOnlyList<RecordedEmailAttempt> Accepted => _recorder.Accepted;

    /// <summary>Queues a response for an exact email address (ignoring display names). Sends succeed by default when the queue is empty.</summary>
    /// <exception cref="ArgumentNullException">The recipient or response is null.</exception>
    /// <exception cref="ArgumentException">The address is empty or whitespace.</exception>
    public void EnqueueResponse(string recipient, SendSingleEmailResponse response)
    {
        Argument.IsNotNullOrWhiteSpace(recipient);
        _recorder.EnqueueResponse(recipient, response);
    }

    /// <summary>Returns the first recorded or future attempt matching the predicate, including refusals.</summary>
    /// <exception cref="ArgumentNullException">The predicate is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled or the recorder was reset.</exception>
    public Task<RecordedEmailAttempt> WaitForAttemptAsync(
        Func<RecordedEmailAttempt, bool> predicate,
        CancellationToken cancellationToken = default
    )
    {
        return _recorder.WaitForAttemptAsync(predicate, cancellationToken);
    }

    /// <summary>Clears attempts, acceptances and queued responses and cancels pending waits.</summary>
    public void Reset() => _recorder.Reset();

    /// <inheritdoc />
    public ValueTask<SendSingleEmailResponse> SendAsync(
        SendSingleEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SendSingleEmailResponse>(cancellationToken);
        }

        request.Validate();
        return _recorder.RecordAsync(_Snapshot(request), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<SendBatchEmailResponse> SendBatchAsync(
        SendBatchEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SendBatchEmailResponse>(cancellationToken);
        }

        request.Validate();
        var emails = request.Emails.Select(_Snapshot).ToArray();
        var responses = _recorder.TryRecordBatch(emails, cancellationToken);
        return responses is null
            ? ValueTask.FromCanceled<SendBatchEmailResponse>(cancellationToken)
            : ValueTask.FromResult(SendBatchEmailResponse.FromResults(responses));
    }

    private static SendSingleEmailRequest _Snapshot(SendSingleEmailRequest request)
    {
        var destination = Argument.IsNotNull(request.Destination);
        return request with
        {
            Destination = destination with
            {
                ToAddresses = _CopyAddresses(destination.ToAddresses),
                CcAddresses = _CopyAddresses(destination.CcAddresses),
                BccAddresses = _CopyAddresses(destination.BccAddresses),
            },
            ReplyTo = [.. request.ReplyTo ?? []],
            Headers = (request.Headers ?? FrozenDictionary<string, string>.Empty).ToFrozenDictionary(
                StringComparer.Ordinal
            ),
            Tags = (request.Tags ?? FrozenDictionary<string, string>.Empty).ToFrozenDictionary(StringComparer.Ordinal),
            Attachments = (request.Attachments ?? [])
                .Select(a => a with { File = a.File.ToArray() })
                .ToImmutableArray(),
        };
    }

    private static ImmutableArray<EmailRequestAddress> _CopyAddresses(IReadOnlyList<EmailRequestAddress> addresses)
    {
        Argument.IsNotNull(addresses);
        var copy = addresses.ToImmutableArray();
        foreach (var address in copy)
        {
            Argument.IsNotNullOrWhiteSpace(Argument.IsNotNull(address).EmailAddress);
        }

        return copy;
    }
}

/// <summary>One email attempt and the response returned for it.</summary>
[PublicAPI]
public sealed record RecordedEmailAttempt
{
    /// <summary>Gets the request captured at send time.</summary>
    public required SendSingleEmailRequest Request { get; init; }

    /// <summary>Gets the scripted or default outcome.</summary>
    public required SendSingleEmailResponse Response { get; init; }
}
