// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Checks;
using Headless.Payments.Paymob.CashOut.Internal;
using Headless.Urls;
using Microsoft.Extensions.Options;

namespace Headless.Payments.Paymob.CashOut;

/// <summary>
/// Low-level HTTP broker for the Paymob CashOut API, which sends money to recipient accounts
/// via mobile wallets, bank cards, or kiosk networks.
/// </summary>
/// <remarks>
/// <para>
/// Every operation returns a <c>PaymobCashOutResult</c> instead of throwing for what Paymob did:
/// <c>Succeeded</c>, <c>Rejected</c> (a 4xx other than 408, a failed disbursement, or a failed authentication, so
/// nothing was applied), or <c>Unknown</c> (a 5xx, a 408, an unreadable body, a timeout, a transport fault,
/// or your cancellation after the request was sent). Only invalid arguments throw.
/// </para>
/// <para>
/// Paymob takes no idempotency key on <c>/disburse</c>, and this broker never retries a POST. After an
/// <c>Unknown</c> payout, wait for the payout callback or call <c>GetTransactionsAsync</c> before you send
/// the payout again; sending it blind can pay the recipient twice.
/// </para>
/// <para>
/// Use the static factory methods on <c>CashOutDisburseRequest</c> (e.g., <c>CashOutDisburseRequest.Vodafone</c>,
/// <c>CashOutDisburseRequest.BankCard</c>) to build correctly-typed disburse requests rather than
/// constructing the record manually.
/// </para>
/// <para>
/// Registered as a transient typed HTTP client by <c>SetupPaymobCashOut.AddPaymobCashOut</c>; the underlying
/// <c>HttpClient</c> is injected by the typed-client factory. Every request URL is composed
/// from <c>PaymobCashOutOptions.ApiBaseUrl</c>, so the client needs no <c>BaseAddress</c>.
/// </para>
/// </remarks>
public interface IPaymobCashOutBroker
{
    /// <summary>
    /// Sends a disbursement to a recipient via the specified channel (wallet, bank card, or kiosk).
    /// </summary>
    /// <param name="request">
    /// The disburse request built with one of the <c>CashOutDisburseRequest</c> factory methods:
    /// <c>Vodafone</c>, <c>Etisalat</c>, <c>Orange</c>, <c>BankWallet</c>, <c>BankCard</c>, or <c>Accept</c>.
    /// </param>
    /// <param name="cancellationToken">
    /// Token to cancel the operation. Cancelling after the request was sent returns <c>Unknown</c>, not an exception.
    /// </param>
    /// <returns>
    /// <c>Succeeded</c> when Paymob reports the payout successful or pending (check <c>CashOutTransaction.IsPending</c>);
    /// <c>Rejected</c> when Paymob answered 4xx (other than 408) or reported <c>disbursement_status</c> <c>failed</c> (the transaction is
    /// in <c>Value</c>); <c>Unknown</c> otherwise. Resolve <c>Unknown</c> by callback or <c>GetTransactionsAsync</c>
    /// before you send the payout again.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the request was sent.</exception>
    Task<PaymobCashOutResult<CashOutTransaction>> DisburseAsync(
        CashOutDisburseRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Retrieves the current available balance (budget) of the Paymob CashOut account.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>
    /// The budget response on <c>Succeeded</c>. Paymob reports the balance as a human-readable sentence in
    /// <c>CashOutBudgetResponse.CurrentBudget</c> (for example, <c>"Your current budget is 888.25 LE"</c>).
    /// A read moves no money, so it is safe to call again after <c>Rejected</c> or <c>Unknown</c>.
    /// </returns>
    /// <remarks>Paymob rate-limits this endpoint to 5 requests per minute.</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the request was sent.</exception>
    Task<PaymobCashOutResult<CashOutBudgetResponse>> GetBudgetAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the status of one or more disbursement transactions by their Paymob transaction IDs.
    /// </summary>
    /// <param name="transactionsIds">The list of Paymob transaction IDs to look up. Must not be empty.</param>
    /// <param name="isBankTransactions">
    /// <see langword="true"/> when the IDs refer to bank-card or bank-wallet transactions;
    /// <see langword="false"/> for mobile-wallet transactions.
    /// </param>
    /// <param name="page">The 1-based page number for paginated results. Must be positive.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>
    /// A paginated page of matching transactions on <c>Succeeded</c>, including the total <c>Count</c> and
    /// next/previous cursor URLs. A read moves no money, so it is safe to call again after <c>Rejected</c> or <c>Unknown</c>.
    /// </returns>
    /// <remarks>Paymob rate-limits this endpoint to 5 requests per minute.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="transactionsIds"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="page"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the request was sent.</exception>
    Task<PaymobCashOutResult<CashOutGetTransactionsResponse>> GetTransactionsAsync(
        IReadOnlyList<string> transactionsIds,
        bool isBankTransactions,
        int page = 1,
        CancellationToken cancellationToken = default
    );
}

internal sealed class PaymobCashOutBroker(
    HttpClient httpClient,
    IPaymobCashOutAuthenticator authenticator,
    IOptionsMonitor<PaymobCashOutOptions> options
) : IPaymobCashOutBroker
{
    private PaymobCashOutOptions Options => options.CurrentValue;

    public async Task<PaymobCashOutResult<CashOutTransaction>> DisburseAsync(
        CashOutDisburseRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        var accessToken = await authenticator.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        if (!accessToken.IsSucceeded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return PaymobCashOutHttp.NotSent<CashOutTransaction>(accessToken.Error);
        }

        var json = JsonSerializer.Serialize(request, CashOutJsonOptions.JsonOptions);

        using var requestMessage = new HttpRequestMessage();

        requestMessage.Method = HttpMethod.Post;
        requestMessage.RequestUri = new Uri(Url.Combine(Options.ApiBaseUrl, "disburse"), UriKind.Absolute);
        requestMessage.Content = new StringContent(json, Encoding.UTF8, "application/json");
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Value);

        var result = await PaymobCashOutHttp
            .SendAsync<CashOutTransaction>(httpClient, requestMessage, _ClassifyDisbursement, cancellationToken)
            .ConfigureAwait(false);

        if (result.Error?.StatusCode is HttpStatusCode.Unauthorized || result.Value?.IsAuthenticationError() is true)
        {
            _InvalidateToken(accessToken.Value);
        }

        return result;
    }

    public async Task<PaymobCashOutResult<CashOutBudgetResponse>> GetBudgetAsync(
        CancellationToken cancellationToken = default
    )
    {
        var accessToken = await authenticator.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        if (!accessToken.IsSucceeded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return PaymobCashOutHttp.NotSent<CashOutBudgetResponse>(accessToken.Error);
        }

        using var request = new HttpRequestMessage();

        request.Method = HttpMethod.Get;
        request.RequestUri = new Uri(Url.Combine(Options.ApiBaseUrl, "budget/inquire/"), UriKind.Absolute);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Value);

        var result = await PaymobCashOutHttp
            .SendAsync<CashOutBudgetResponse>(httpClient, request, classify: null, cancellationToken)
            .ConfigureAwait(false);

        if (result.Error?.StatusCode is HttpStatusCode.Unauthorized)
        {
            _InvalidateToken(accessToken.Value);
        }

        return result;
    }

    public async Task<PaymobCashOutResult<CashOutGetTransactionsResponse>> GetTransactionsAsync(
        IReadOnlyList<string> transactionsIds,
        bool isBankTransactions,
        int page = 1,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(transactionsIds);
        Argument.IsPositive(page);

        var accessToken = await authenticator.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        if (!accessToken.IsSucceeded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return PaymobCashOutHttp.NotSent<CashOutGetTransactionsResponse>(accessToken.Error);
        }

        var json = JsonSerializer.Serialize(
            new CashOutGetTransactionsRequest
            {
                TransactionsIds = transactionsIds,
                IsBankTransactions = isBankTransactions,
            },
            CashOutJsonOptions.JsonOptions
        );

        using var request = new HttpRequestMessage();

        request.Method = HttpMethod.Get;
        request.RequestUri = Url.Combine(Options.ApiBaseUrl, "transaction/inquire/")
            .SetQueryParam("page", page.ToString(CultureInfo.InvariantCulture))
            .ToUri();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Value);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var result = await PaymobCashOutHttp
            .SendAsync<CashOutGetTransactionsResponse>(httpClient, request, classify: null, cancellationToken)
            .ConfigureAwait(false);

        if (result.Error?.StatusCode is HttpStatusCode.Unauthorized)
        {
            _InvalidateToken(accessToken.Value);
        }

        return result;
    }

    private void _InvalidateToken(string token)
    {
        if (authenticator is PaymobCashOutAuthenticator cashOutAuthenticator)
        {
            cashOutAuthenticator.InvalidateToken(token);
        }
    }

    // Paymob answers a refused payout with 200 and disbursement_status "failed", so the body, not the status
    // code, decides. A status this client does not know may still have paid, so it stays unknown.
    private static PaymobCashOutOutcome _ClassifyDisbursement(CashOutTransaction transaction)
    {
        if (transaction.IsSuccess() || transaction.IsPending())
        {
            return PaymobCashOutOutcome.Succeeded;
        }

        return transaction.IsFailed() ? PaymobCashOutOutcome.Rejected : PaymobCashOutOutcome.Unknown;
    }
}
