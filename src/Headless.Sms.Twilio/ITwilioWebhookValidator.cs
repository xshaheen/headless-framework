// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Sms.Twilio;

/// <summary>
/// Verifies incoming Twilio webhook requests against the <c>X-Twilio-Signature</c> header using the configured
/// <see cref="TwilioSmsOptions.StatusCallbackUrl"/> and <see cref="TwilioSmsOptions.AuthToken"/>.
/// </summary>
/// <remarks>
/// Reconstructs the signed URL from the configured public <see cref="TwilioSmsOptions.StatusCallbackUrl"/> and the
/// incoming request's raw query string rather than from the server's local host/path, so verification remains accurate
/// behind reverse proxies and path prefixes.
/// </remarks>
[PublicAPI]
public interface ITwilioWebhookValidator
{
    /// <summary>
    /// Validates the <c>X-Twilio-Signature</c> header of a form-encoded Twilio webhook request.
    /// </summary>
    /// <param name="queryString">
    /// The raw query string of the incoming request (with or without a leading <c>?</c>), or
    /// <see langword="null"/> / empty when none was sent.
    /// </param>
    /// <param name="formParameters">The form parameters posted in the request body.</param>
    /// <param name="signature">The value of the <c>X-Twilio-Signature</c> request header.</param>
    /// <returns>
    /// <see langword="true"/> when the signature matches the configured callback URL, query string, and form body;
    /// <see langword="false"/> when the signature is invalid, missing, or <see cref="TwilioSmsOptions.AuthToken"/>
    /// or <see cref="TwilioSmsOptions.StatusCallbackUrl"/> is not configured.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="formParameters"/> is <see langword="null"/>.</exception>
    bool Validate(string? queryString, IReadOnlyDictionary<string, string> formParameters, string? signature);
}
