// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

internal partial class PaymobCashInBroker
{
    private async Task<PaymobCashInResult<TResponse>> _PostAsync<TRequest, TResponse>(
        string url,
        TRequest request,
        Func<TResponse, PaymobCashInOutcome>? classify,
        CancellationToken cancellationToken
    )
    {
        // Serialize eagerly before sending so any serialization fault surfaces immediately instead of being caught
        // inside PaymobCashInHttp.SendAsync and misreported as Unknown ("may have been applied").
        var json = JsonSerializer.Serialize(request, CashInJsonOptions.JsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        return await PaymobCashInHttp
            .SendAsync(httpClient, httpRequest, classify, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PaymobCashInResult<TResponse>> _PostWithTokenAuthAsync<TRequest, TResponse>(
        string url,
        TRequest request,
        Func<TResponse, PaymobCashInOutcome>? classify,
        CancellationToken cancellationToken
    )
    {
        var json = JsonSerializer.Serialize(request, CashInJsonOptions.JsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Token", Options.SecretKey);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        return await PaymobCashInHttp
            .SendAsync(httpClient, httpRequest, classify, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PaymobCashInResult<TResponse>> _GetWithBearerAuthAsync<TResponse>(
        string url,
        CancellationToken cancellationToken
    )
    {
        var authToken = await authenticator.GetAuthenticationTokenAsync(cancellationToken).ConfigureAwait(false);

        if (!authToken.IsSucceeded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return PaymobCashInHttp.NotSent<TResponse>(authToken.Error);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken.Value);

        var result = await PaymobCashInHttp
            .SendAsync<TResponse>(httpClient, request, classify: null, cancellationToken)
            .ConfigureAwait(false);

        _InvalidateTokenIfUnauthorized(result, authToken.Value);

        return result;
    }

    private void _InvalidateTokenIfUnauthorized<T>(PaymobCashInResult<T> result, string token)
    {
        if (
            result.Error?.StatusCode is HttpStatusCode.Unauthorized
            && authenticator is PaymobCashInAuthenticator cashInAuthenticator
        )
        {
            cashInAuthenticator.InvalidateToken(token);
        }
    }

    // Paymob answers a declined charge, refund, or void with 200 and a transaction whose success and pending
    // flags are both false, so the body decides. A pending transaction (3-D Secure, a wallet OTP, a kiosk bill)
    // was accepted; its final state arrives by callback.
    private static PaymobCashInOutcome _ClassifyTransaction(bool success, bool pending)
    {
        return success || pending ? PaymobCashInOutcome.Succeeded : PaymobCashInOutcome.Rejected;
    }

    private static PaymobCashInOutcome _ClassifyStringFlags(string? success, string? pending)
    {
        var parsedSuccess = _ParseBooleanFlag(success);
        var parsedPending = _ParseBooleanFlag(pending);

        if (parsedSuccess is true || parsedPending is true)
        {
            return PaymobCashInOutcome.Succeeded;
        }

        // Only explicit "false" on both flags proves a definite rejection; null, empty, or unrecognized text
        // leaves the outcome unknown so the caller does not retry a payment that may have succeeded.
        return parsedSuccess is false && parsedPending is false
            ? PaymobCashInOutcome.Rejected
            : PaymobCashInOutcome.Unknown;
    }

    private static bool? _ParseBooleanFlag(string? flag)
    {
        if (string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }
}
