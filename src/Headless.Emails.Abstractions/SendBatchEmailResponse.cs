// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Emails;

/// <summary>
/// Represents the outcome of a batch email send: one <see cref="SendSingleEmailResponse"/> per email in
/// <see cref="SendBatchEmailRequest.Emails"/>, in the same order.
/// </summary>
[MustUse("check AllSucceeded or Results")]
public sealed class SendBatchEmailResponse
{
    private SendBatchEmailResponse(IReadOnlyList<SendSingleEmailResponse> results, int successCount)
    {
        Results = results;
        SuccessCount = successCount;
    }

    /// <summary>Gets per-email outcomes in request order.</summary>
    public IReadOnlyList<SendSingleEmailResponse> Results { get; }

    /// <summary>Gets the number of emails in the batch that the provider accepted.</summary>
    public int SuccessCount { get; }

    /// <summary>Gets the number of emails in the batch that failed.</summary>
    public int FailureCount => Results.Count - SuccessCount;

    /// <summary>Gets a value indicating whether every email in the batch succeeded.</summary>
    public bool AllSucceeded => SuccessCount == Results.Count;

    /// <summary>Gets a value indicating whether at least one email in the batch succeeded.</summary>
    public bool AnySucceeded => SuccessCount > 0;

    /// <summary>Creates a batch response from explicit per-email outcomes.</summary>
    /// <param name="results">One outcome per requested email, in request order.</param>
    /// <returns>A new <see cref="SendBatchEmailResponse"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="results"/> or any element is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="results"/> is empty.</exception>
    public static SendBatchEmailResponse FromResults(IReadOnlyList<SendSingleEmailResponse> results)
    {
        Argument.IsNotNull(results);
        Argument.IsNotEmpty(results);

        var successCount = 0;

        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            Argument.IsNotNull(result, nameof(results));

            if (result.Success)
            {
                successCount++;
            }
        }

        return new SendBatchEmailResponse(results, successCount);
    }

    /// <summary>
    /// Creates a batch response that applies one aggregate <paramref name="outcome"/> to every entry in a batch
    /// of size <paramref name="count"/> (for example when a transport fault, strict-mode rejection, or provider-level
    /// error rejects the entire batch).
    /// </summary>
    /// <param name="count">The number of emails in the request batch. Must be positive.</param>
    /// <param name="outcome">The single outcome to mirror across all entries.</param>
    /// <returns>A new <see cref="SendBatchEmailResponse"/> instance.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="outcome"/> is <see langword="null"/>.</exception>
    public static SendBatchEmailResponse FromAggregate(int count, SendSingleEmailResponse outcome)
    {
        Argument.IsPositive(count);
        Argument.IsNotNull(outcome);

        var results = new SendSingleEmailResponse[count];
        Array.Fill(results, outcome);

        return new SendBatchEmailResponse(results, outcome.Success ? count : 0);
    }
}
