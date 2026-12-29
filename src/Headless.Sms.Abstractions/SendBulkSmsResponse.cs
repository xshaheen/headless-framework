// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Sms;

/// <summary>Represents the outcome of a bulk send: one <see cref="SmsRecipientResult"/> per recipient, in request order.</summary>
/// <remarks>
/// Providers that return per-recipient detail (for example Infobip) populate each result individually.
/// Providers whose API reports a single status for the whole batch use <see cref="FromAggregate"/> to apply
/// that one outcome to every recipient — in that case <see cref="AllSucceeded"/> reflects the batch status,
/// but the per-recipient breakdown is identical for all entries.
/// </remarks>
[MustUse("check AllSucceeded or Results")]
public sealed class SendBulkSmsResponse
{
    private SendBulkSmsResponse(IReadOnlyList<SmsRecipientResult> results, string? providerBatchId)
    {
        Results = results;
        ProviderBatchId = providerBatchId;
    }

    /// <summary>Gets per-recipient outcomes in request order.</summary>
    public IReadOnlyList<SmsRecipientResult> Results { get; }

    /// <summary>
    /// Gets the provider-assigned identifier for the batch when the backend returns one (for example the
    /// Infobip bulk id). May be <see langword="null"/> when the provider does not expose one.
    /// </summary>
    public string? ProviderBatchId { get; }

    /// <summary>Gets a value indicating whether the provider accepted every recipient.</summary>
    public bool AllSucceeded => Results.All(static r => r.Result.Success);

    /// <summary>Gets a value indicating whether the provider accepted at least one recipient.</summary>
    public bool AnySucceeded => Results.Any(static r => r.Result.Success);

    /// <summary>Creates a bulk send response from explicit per-recipient results.</summary>
    /// <param name="results">One result per recipient.</param>
    /// <param name="providerBatchId">The provider-assigned batch identifier, when available.</param>
    /// <returns>A new <see cref="SendBulkSmsResponse"/> instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="results"/> is <see langword="null"/>, or any entry (or its destination/result) is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="results"/> is empty.</exception>
    public static SendBulkSmsResponse FromResults(
        IReadOnlyList<SmsRecipientResult> results,
        string? providerBatchId = null
    )
    {
        Argument.IsNotNull(results);
        Argument.IsNotEmpty(results);

        foreach (var result in results)
        {
            Argument.IsNotNull(result, paramName: nameof(results));
            Argument.IsNotNull(result.Destination, paramName: nameof(results));
            Argument.IsNotNull(result.Result, paramName: nameof(results));
        }

        return new SendBulkSmsResponse(results, providerBatchId);
    }

    /// <summary>
    /// Creates a response that applies one aggregate <paramref name="outcome"/> to every recipient. Used by
    /// providers whose API reports a single status for the whole batch rather than per-recipient detail.
    /// </summary>
    /// <param name="destinations">The recipients the outcome applies to.</param>
    /// <param name="outcome">The single outcome to mirror onto every recipient.</param>
    /// <param name="providerBatchId">The provider-assigned batch identifier, when available.</param>
    /// <returns>A new <see cref="SendBulkSmsResponse"/> instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="destinations"/>, any element of <paramref name="destinations"/>, or <paramref name="outcome"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="destinations"/> is empty.</exception>
    public static SendBulkSmsResponse FromAggregate(
        IEnumerable<SmsRequestDestination> destinations,
        SendSingleSmsResponse outcome,
        string? providerBatchId = null
    )
    {
        Argument.IsNotNull(destinations);
        Argument.IsNotNull(outcome);

        var results = new List<SmsRecipientResult>();

        foreach (var destination in destinations)
        {
            Argument.IsNotNull(destination, paramName: nameof(destinations));
            results.Add(new SmsRecipientResult(destination, outcome));
        }

        Argument.IsNotEmpty(results, paramName: nameof(destinations));

        return new SendBulkSmsResponse(results, providerBatchId);
    }
}

/// <summary>Represents the send outcome for one recipient within a bulk send.</summary>
/// <param name="Destination">The recipient associated with the outcome.</param>
/// <param name="Result">The single-send outcome for the recipient.</param>
public sealed record SmsRecipientResult(SmsRequestDestination Destination, SendSingleSmsResponse Result);
