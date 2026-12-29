// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Headless.Checks;
using Headless.Emails.Aws.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Emails.Aws.Tracking;

/// <summary>
/// Verifies that a body posted to a public HTTPS endpoint is an authentic Amazon SNS message of a configured topic,
/// and reads the Amazon SES event it carries. Register it with <c>AddHeadlessSesWebhooks</c>.
/// </summary>
/// <remarks>
/// <para>
/// A message is accepted only when its signed <c>TopicArn</c> is one of <see cref="SesWebhookOptions.TopicArns"/>
/// and its signature matches a certificate read over HTTPS from the SNS endpoint of that topic's region. Everything
/// that can be decided from the body alone is decided before any network request.
/// </para>
/// <para>
/// There is no replay window, because a retry policy or a dead-letter queue can deliver a message long after it was
/// published, with the original timestamp. Skip repeats by <see cref="SesWebhookMessage.MessageId"/>.
/// </para>
/// </remarks>
/// <param name="httpClientFactory">Creates the <see cref="HttpClientName"/> client.</param>
/// <param name="options">The accepted topics.</param>
/// <param name="timeProvider">The clock the certificate's validity period is checked against.</param>
/// <param name="logger">The logger.</param>
public sealed class SesWebhookVerifier(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<SesWebhookOptions> options,
    TimeProvider timeProvider,
    ILogger<SesWebhookVerifier> logger
)
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> that reads signing certificates and confirms subscriptions. A test
    /// replaces its primary handler.
    /// </summary>
    public const string HttpClientName = "Headless:AwsSesWebhook";

    // Keyed by URL. Only a certificate the SNS endpoint served is added, so posted bodies cannot grow it.
    private readonly ConcurrentDictionary<string, SigningCertificate> _certificates = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory _httpClientFactory = Argument.IsNotNull(httpClientFactory);
    private readonly IOptionsMonitor<SesWebhookOptions> _options = Argument.IsNotNull(options);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly ILogger<SesWebhookVerifier> _logger = Argument.IsNotNull(logger);

    /// <summary>Decides whether a posted body is an authentic message of a configured topic.</summary>
    /// <param name="rawPayload">
    /// The request body exactly as received. SNS posts it as <c>text/plain</c>, so read the body as text instead of
    /// binding it as JSON.
    /// </param>
    /// <param name="cancellationToken">Cancels the certificate read.</param>
    /// <returns>
    /// The verified message, a refusal, or <see cref="SesWebhookStatus.CertificateUnavailable"/>. An unauthentic
    /// body never throws.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<SesWebhookVerificationResult> VerifyAsync(
        string? rawPayload,
        CancellationToken cancellationToken = default
    )
    {
        var current = _options.CurrentValue;

        if (_Parse(rawPayload) is not var (envelope, type, publishedAt, signature))
        {
            return _Refuse(SesWebhookRefusalReason.MalformedMessage);
        }

        if (!current.TopicArns.Contains(envelope.TopicArn!, StringComparer.Ordinal))
        {
            return _Refuse(SesWebhookRefusalReason.UnknownTopic);
        }

        if (_GetHashAlgorithm(envelope.SignatureVersion, current) is not { } hashAlgorithm)
        {
            return _Refuse(SesWebhookRefusalReason.UnsupportedSignatureVersion);
        }

        var host = SnsHost.FromTopicArn(envelope.TopicArn!);

        if (!SnsHost.IsCertificateUrl(envelope.SigningCertUrl, host, out var certificateUrl))
        {
            return _Refuse(SesWebhookRefusalReason.UntrustedCertificateUrl);
        }

        Uri? subscribeUrl = null;

        if (
            type is not SesWebhookMessageType.Notification
            && !SnsHost.IsSubscribeUrl(envelope.SubscribeUrl, host, out subscribeUrl)
        )
        {
            return _Refuse(SesWebhookRefusalReason.UntrustedSubscribeUrl);
        }

        if (await _GetCertificateAsync(certificateUrl, cancellationToken).ConfigureAwait(false) is not { } certificate)
        {
            return SesWebhookVerificationResult.CertificateUnavailable;
        }

        if (!certificate.Verify(envelope.GetSignedBytes(), signature, hashAlgorithm))
        {
            return _Refuse(SesWebhookRefusalReason.InvalidSignature);
        }

        var isNotification = type is SesWebhookMessageType.Notification;

        return SesWebhookVerificationResult.Verified(
            new SesWebhookMessage
            {
                Type = type,
                MessageId = envelope.MessageId!,
                TopicArn = envelope.TopicArn!,
                PublishedAt = publishedAt,
                Body = isNotification ? envelope.Message : null,
                Notification = isNotification ? _ReadEvent(envelope) : null,
                SubscribeUrl = type is SesWebhookMessageType.SubscriptionConfirmation ? subscribeUrl : null,
            }
        );
    }

    /// <summary>Confirms the subscription that a verified message asks about, so SNS starts delivering events.</summary>
    /// <param name="message">
    /// A verified message whose type is <see cref="SesWebhookMessageType.SubscriptionConfirmation"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see langword="true"/> when SNS confirmed the subscription; <see langword="false"/> when the request failed.
    /// Answer 5xx then, so SNS sends the confirmation again.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is of another type.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<bool> ConfirmSubscriptionAsync(
        SesWebhookMessage message,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(message);

        Argument.IsTrue(
            message.SubscribeUrl is not null,
            $"Only a {nameof(SesWebhookMessageType.SubscriptionConfirmation)} message can be confirmed; this one is a {message.Type}.",
            nameof(message)
        );

        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client
                .GetAsync(message.SubscribeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogSubscriptionNotConfirmed(message.TopicArn, (int)response.StatusCode, exceptionType: null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // The type only: an exception message can contain the subscribe URL and its token.
            _logger.LogSubscriptionNotConfirmed(message.TopicArn, statusCode: null, e.GetType().Name);
        }

        return false;
    }

    private SesWebhookVerificationResult _Refuse(SesWebhookRefusalReason reason)
    {
        _logger.LogMessageRefused(_FormatRefusalReason(reason));

        return SesWebhookVerificationResult.Refused(reason);
    }

    private static string _FormatRefusalReason(SesWebhookRefusalReason reason)
    {
        return reason switch
        {
            SesWebhookRefusalReason.MalformedMessage => "MalformedMessage",
            SesWebhookRefusalReason.UnknownTopic => "UnknownTopic",
            SesWebhookRefusalReason.UnsupportedSignatureVersion => "UnsupportedSignatureVersion",
            SesWebhookRefusalReason.UntrustedCertificateUrl => "UntrustedCertificateUrl",
            SesWebhookRefusalReason.UntrustedSubscribeUrl => "UntrustedSubscribeUrl",
            SesWebhookRefusalReason.InvalidSignature => "InvalidSignature",
            _ => "Unknown",
        };
    }

    private static (
        SnsEnvelope Envelope,
        SesWebhookMessageType Type,
        DateTimeOffset PublishedAt,
        byte[] Signature
    )? _Parse(string? rawPayload)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            return null;
        }

        SnsEnvelope? envelope;

        try
        {
            envelope = JsonSerializer.Deserialize(rawPayload, SesWebhookJsonSerializerContext.Default.SnsEnvelope);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            // ArgumentException: the text has an unpaired surrogate, so it has no UTF-8 form.
            return null;
        }

        if (
            envelope is null
            || envelope.Message is null
            || string.IsNullOrWhiteSpace(envelope.MessageId)
            || string.IsNullOrWhiteSpace(envelope.TopicArn)
            || string.IsNullOrWhiteSpace(envelope.Signature)
            || _ParseType(envelope.Type) is not { } type
            || (type is not SesWebhookMessageType.Notification && string.IsNullOrWhiteSpace(envelope.Token))
            || envelope.HasAmbiguousSignedText()
            || !DateTimeOffset.TryParse(
                envelope.Timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var publishedAt
            )
        )
        {
            return null;
        }

        try
        {
            return (envelope, type, publishedAt, Convert.FromBase64String(envelope.Signature));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static SesWebhookMessageType? _ParseType(string? type)
    {
        return type switch
        {
            SnsEnvelope.NotificationType => SesWebhookMessageType.Notification,
            SnsEnvelope.SubscriptionConfirmationType => SesWebhookMessageType.SubscriptionConfirmation,
            SnsEnvelope.UnsubscribeConfirmationType => SesWebhookMessageType.UnsubscribeConfirmation,
            _ => null,
        };
    }

    private static HashAlgorithmName? _GetHashAlgorithm(string? signatureVersion, SesWebhookOptions options)
    {
        return signatureVersion switch
        {
            "2" => HashAlgorithmName.SHA256,
            "1" when options.AllowSignatureVersion1 => HashAlgorithmName.SHA1,
            _ => null,
        };
    }

    private async ValueTask<SigningCertificate?> _GetCertificateAsync(Uri url, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();

        if (_certificates.TryGetValue(url.AbsoluteUri, out var cached) && cached.IsValidAt(now))
        {
            return cached;
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogCertificateUnavailable((int)response.StatusCode, exceptionType: null);

                return null;
            }

            var pem = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var certificate = SigningCertificate.FromPem(pem);

            if (!certificate.IsValidAt(now))
            {
                _logger.LogCertificateOutsideValidityPeriod(certificate.NotBefore, certificate.NotAfter);

                return null;
            }

            _certificates[url.AbsoluteUri] = certificate;

            return certificate;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogCertificateUnavailable(statusCode: null, e.GetType().Name);

            return null;
        }
    }

    private EmailTrackingNotification? _ReadEvent(SnsEnvelope envelope)
    {
        try
        {
            var notification = JsonSerializer.Deserialize(
                envelope.Message!,
                SesWebhookJsonSerializerContext.Default.EmailTrackingNotification
            );

            // Both are declared non-null, so a record without them must not reach the caller.
            if (notification is { Mail: not null } && !string.IsNullOrWhiteSpace(notification.EventType))
            {
                return notification;
            }
        }
        catch (JsonException)
        {
            // Not an SES event record; reported below.
        }

        _logger.LogNotificationWithoutEvent(envelope.MessageId!);

        return null;
    }

    // The key is kept as parameters because an RSA instance is not safe for concurrent use.
    private sealed record SigningCertificate(RSAParameters PublicKey, DateTimeOffset NotBefore, DateTimeOffset NotAfter)
    {
        public static SigningCertificate FromPem(string pem)
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            using var rsa = certificate.GetRSAPublicKey()
                ?? throw new CryptographicException("The signing certificate has no RSA public key.");

            return new(
                rsa.ExportParameters(includePrivateParameters: false),
                new DateTimeOffset(certificate.NotBefore),
                new DateTimeOffset(certificate.NotAfter)
            );
        }

        public bool IsValidAt(DateTimeOffset instant) => instant >= NotBefore && instant <= NotAfter;

        public bool Verify(byte[] data, byte[] signature, HashAlgorithmName hashAlgorithm)
        {
            using var rsa = RSA.Create(PublicKey);

            return rsa.VerifyData(data, signature, hashAlgorithm, RSASignaturePadding.Pkcs1);
        }
    }
}

internal static partial class SesWebhookVerifierLoggerExtensions
{
    [LoggerMessage(
        EventId = 4,
        EventName = "SesWebhookMessageRefused",
        Level = LogLevel.Warning,
        Message = "Refused a message posted to the SES webhook. Reason={Reason}"
    )]
    internal static partial void LogMessageRefused(this ILogger logger, string reason);

    [LoggerMessage(
        EventId = 5,
        EventName = "SesWebhookCertificateUnavailable",
        Level = LogLevel.Warning,
        Message = "Could not read the Amazon SNS signing certificate. HttpStatusCode={StatusCode}, ExceptionType={ExceptionType}"
    )]
    internal static partial void LogCertificateUnavailable(this ILogger logger, int? statusCode, string? exceptionType);

    [LoggerMessage(
        EventId = 6,
        EventName = "SesWebhookCertificateOutsideValidityPeriod",
        Level = LogLevel.Warning,
        Message = "The Amazon SNS signing certificate is outside its validity period. NotBefore={NotBefore}, NotAfter={NotAfter}"
    )]
    internal static partial void LogCertificateOutsideValidityPeriod(
        this ILogger logger,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter
    );

    [LoggerMessage(
        EventId = 7,
        EventName = "SesWebhookNotificationWithoutEvent",
        Level = LogLevel.Warning,
        Message = "An authentic Amazon SNS notification carries no readable SES event record. MessageId={MessageId}"
    )]
    internal static partial void LogNotificationWithoutEvent(this ILogger logger, string messageId);

    [LoggerMessage(
        EventId = 8,
        EventName = "SesWebhookSubscriptionNotConfirmed",
        Level = LogLevel.Warning,
        Message = "Amazon SNS did not confirm the subscription. TopicArn={TopicArn}, HttpStatusCode={StatusCode}, ExceptionType={ExceptionType}"
    )]
    internal static partial void LogSubscriptionNotConfirmed(
        this ILogger logger,
        string topicArn,
        int? statusCode,
        string? exceptionType
    );
}
