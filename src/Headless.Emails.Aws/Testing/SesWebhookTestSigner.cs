// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Headless.Checks;
using Headless.Emails.Aws.Internal;
using Headless.Emails.Aws.Tracking;

namespace Headless.Emails.Aws.Testing;

/// <summary>
/// Signs messages the way Amazon SNS does, with a throwaway key, so a test can post them to the application's
/// endpoint without the network.
/// </summary>
/// <remarks>
/// The verifier trusts the signer only because the test makes <see cref="CreateHttpMessageHandler"/> the primary
/// handler of the <see cref="SesWebhookVerifier.HttpClientName"/> client, which then reads the signer's certificate
/// where it would read Amazon's. Every verification rule still runs.
/// </remarks>
public sealed class SesWebhookTestSigner : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);
    private readonly TimeProvider _timeProvider;
    private readonly string _certificatePem;
    private readonly string _certificateUrl;
    private readonly string _host;
#pragma warning disable IDE0032 // Interlocked.Increment and Volatile.Read require a backing field.
    private int _confirmationCount;
#pragma warning restore IDE0032

    /// <summary>Initializes a signer for one topic.</summary>
    /// <param name="topicArn">The topic the messages come from. Configure the same ARN in the application.</param>
    /// <param name="timeProvider">
    /// The clock for message timestamps and the certificate's validity period. Pass the one the application uses.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="topicArn"/> is blank or not an ARN.</exception>
    public SesWebhookTestSigner(string topicArn, TimeProvider? timeProvider = null)
    {
        TopicArn = Argument.IsNotNullOrWhiteSpace(topicArn);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _host = SnsHost.FromTopicArn(topicArn);

        var now = _timeProvider.GetUtcNow();
        var request = new CertificateRequest(
            "CN=sns.amazonaws.com",
            _key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        _certificatePem = certificate.ExportCertificatePem();
        _certificateUrl = $"https://{_host}/SimpleNotificationService-{certificate.Thumbprint}.pem";
    }

    /// <summary>Gets the topic the messages come from.</summary>
    public string TopicArn { get; }

    /// <summary>Gets how many times the application confirmed a subscription through this signer's handler.</summary>
    public int ConfirmationCount => Volatile.Read(ref _confirmationCount);

    /// <summary>Creates the body SNS posts for a message published to the topic.</summary>
    /// <param name="message">The published text; for an SES event, its JSON record.</param>
    /// <param name="subject">The optional subject. SES sets one.</param>
    /// <param name="messageId">The message id, or <see langword="null"/> for a new one.</param>
    /// <returns>The signed request body.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    public string SignNotification(string message, string? subject = null, string? messageId = null)
    {
        Argument.IsNotNull(message);

        return _Sign(
            new SnsEnvelope
            {
                Type = SnsEnvelope.NotificationType,
                MessageId = messageId ?? _NewId(),
                TopicArn = TopicArn,
                Subject = subject,
                Message = message,
                Timestamp = _Now(),
                SignatureVersion = "2",
                SigningCertUrl = _certificateUrl,
            }
        );
    }

    /// <summary>Creates the body SNS posts when the endpoint is subscribed to the topic.</summary>
    /// <returns>The signed request body.</returns>
    public string SignSubscriptionConfirmation()
    {
        var token = _NewId();

        return _Sign(
            new SnsEnvelope
            {
                Type = SnsEnvelope.SubscriptionConfirmationType,
                MessageId = _NewId(),
                Token = token,
                TopicArn = TopicArn,
                Message = $"You have chosen to subscribe to the topic {TopicArn}.",
                SubscribeUrl = $"https://{_host}/?Action=ConfirmSubscription&TopicArn={TopicArn}&Token={token}",
                Timestamp = _Now(),
                SignatureVersion = "2",
                SigningCertUrl = _certificateUrl,
            }
        );
    }

    /// <summary>
    /// Creates the handler that stands in for Amazon SNS: it serves this signer's certificate and accepts
    /// subscription confirmations. Any other request gets 404.
    /// </summary>
    /// <returns>A new handler. Create one each time the HTTP client factory asks, because the factory disposes it.</returns>
    public HttpMessageHandler CreateHttpMessageHandler() => new Handler(this);

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();

    private string _Sign(SnsEnvelope envelope)
    {
        envelope.Signature = Convert.ToBase64String(
            _key.SignData(envelope.GetSignedBytes(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        );

        return JsonSerializer.Serialize(envelope, SesWebhookJsonSerializerContext.Default.SnsEnvelope);
    }

    private string _Now()
    {
        return _timeProvider.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static string _NewId() => Guid.NewGuid().ToString("D");

    private sealed class Handler(SesWebhookTestSigner signer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            return Task.FromResult(_Respond(request.RequestUri!));
        }

        private HttpResponseMessage _Respond(Uri url)
        {
            if (string.Equals(url.AbsoluteUri, signer._certificateUrl, StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK) { Content = new StringContent(signer._certificatePem) };
            }

            if (
                string.Equals(url.Host, signer._host, StringComparison.Ordinal)
                && url.Query.StartsWith("?Action=ConfirmSubscription&", StringComparison.Ordinal)
            )
            {
                Interlocked.Increment(ref signer._confirmationCount);

                return new(HttpStatusCode.OK);
            }

            return new(HttpStatusCode.NotFound);
        }
    }
}
