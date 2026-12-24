// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Options;
using Twilio.Security;

namespace Headless.Sms.Twilio;

/// <summary>
/// Default <see cref="ITwilioWebhookValidator"/> backed by Twilio's <see cref="RequestValidator"/> and the configured
/// <see cref="TwilioSmsOptions"/>.
/// </summary>
[PublicAPI]
public sealed class TwilioWebhookValidator(IOptionsMonitor<TwilioSmsOptions> optionsMonitor, string? optionsName = null)
    : ITwilioWebhookValidator
{
    /// <summary>The HTTP header carrying Twilio's HMAC webhook signature.</summary>
    public const string SignatureHeaderName = "X-Twilio-Signature";

    /// <inheritdoc />
    public bool Validate(string? queryString, IReadOnlyDictionary<string, string> formParameters, string? signature)
    {
        Argument.IsNotNull(formParameters);

        var options = optionsMonitor.Get(optionsName);

        if (
            string.IsNullOrEmpty(options.AuthToken)
            || string.IsNullOrWhiteSpace(options.StatusCallbackUrl)
            || string.IsNullOrEmpty(signature)
        )
        {
            return false;
        }

        return Validate(options.AuthToken, options.StatusCallbackUrl, queryString, formParameters, signature);
    }

    /// <summary>
    /// Validates a Twilio <c>X-Twilio-Signature</c> header directly against explicit credentials and callback URL.
    /// </summary>
    /// <param name="authToken">The Twilio Account Auth Token used to sign webhooks.</param>
    /// <param name="statusCallbackUrl">The configured public callback URL (any query or fragment on it is stripped and replaced with <paramref name="queryString"/>).</param>
    /// <param name="queryString">The raw query string of the incoming request (with or without a leading <c>?</c>), or <see langword="null"/> / empty.</param>
    /// <param name="formParameters">The form parameters posted in the request body.</param>
    /// <param name="signature">The value of the <c>X-Twilio-Signature</c> request header.</param>
    /// <returns><see langword="true"/> when the signature is valid; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="formParameters"/> is <see langword="null"/>.</exception>
    public static bool Validate(
        string authToken,
        string statusCallbackUrl,
        string? queryString,
        IReadOnlyDictionary<string, string> formParameters,
        string? signature
    )
    {
        Argument.IsNotNull(formParameters);

        if (
            string.IsNullOrEmpty(authToken)
            || string.IsNullOrWhiteSpace(statusCallbackUrl)
            || string.IsNullOrEmpty(signature)
        )
        {
            return false;
        }

        var signedUrl = _BuildSignedUrl(statusCallbackUrl, queryString);
        var parameters =
            formParameters as IDictionary<string, string>
            ?? new Dictionary<string, string>(formParameters, StringComparer.Ordinal);

        return new RequestValidator(authToken).Validate(signedUrl, parameters, signature);
    }

    private static string _BuildSignedUrl(string statusCallbackUrl, string? queryString)
    {
        var cutIndex = statusCallbackUrl.IndexOfAny(['?', '#']);
        var baseUrl = cutIndex >= 0 ? statusCallbackUrl[..cutIndex] : statusCallbackUrl;

        if (string.IsNullOrEmpty(queryString))
        {
            return baseUrl;
        }

        var normalizedQuery = queryString.StartsWith('?', StringComparison.Ordinal) ? queryString : "?" + queryString;

        return baseUrl + normalizedQuery;
    }
}
