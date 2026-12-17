// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

internal static class WebPushTestRig
{
    public sealed record VapidKeyPair(string PublicKey, string PrivateKey, byte[] PublicKeyBytes);

    public sealed class TestSubscription : IDisposable
    {
        public required string Json { get; init; }

        public required string Endpoint { get; init; }

        public required string P256dh { get; init; }

        public required string Auth { get; init; }

        public required byte[] PublicKeyBytes { get; init; }

        public required byte[] AuthBytes { get; init; }

        public required ECDiffieHellman UserAgentKey { get; init; }

        public void Dispose()
        {
            UserAgentKey.Dispose();
        }
    }

    public sealed record CapturedRequest(
        HttpMethod Method,
        Uri RequestUri,
        string? Authorization,
        string? Ttl,
        string? Urgency,
        string? Topic,
        string? ContentType,
        string? ContentEncoding,
        byte[] Body
    );

    public static VapidKeyPair CreateVapidKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(includePrivateParameters: true);
        var publicKeyBytes = new byte[65];
        publicKeyBytes[0] = 0x04;
        parameters.Q.X!.CopyTo(publicKeyBytes, 1 + (32 - parameters.Q.X!.Length));
        parameters.Q.Y!.CopyTo(publicKeyBytes, 33 + (32 - parameters.Q.Y!.Length));

        var privateKeyBytes = new byte[32];
        parameters.D!.CopyTo(privateKeyBytes, 32 - parameters.D!.Length);

        return new VapidKeyPair(
            Base64Url.EncodeToString(publicKeyBytes),
            Base64Url.EncodeToString(privateKeyBytes),
            publicKeyBytes
        );
    }

    public static TestSubscription CreateSubscription(
        string endpoint = "https://push.example.test/sub/secret-token-12345"
    )
    {
        var uaKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var parameters = uaKey.ExportParameters(includePrivateParameters: false);

        var publicKeyBytes = new byte[65];
        publicKeyBytes[0] = 0x04;
        parameters.Q.X!.CopyTo(publicKeyBytes, 1 + (32 - parameters.Q.X!.Length));
        parameters.Q.Y!.CopyTo(publicKeyBytes, 33 + (32 - parameters.Q.Y!.Length));

        var authBytes = new byte[16];
        RandomNumberGenerator.Fill(authBytes);

        var p256dh = Base64Url.EncodeToString(publicKeyBytes);
        var auth = Base64Url.EncodeToString(authBytes);

        var json = JsonSerializer.Serialize(
            new
            {
                endpoint,
                expirationTime = (long?)null,
                keys = new { p256dh, auth },
            }
        );

        return new TestSubscription
        {
            Json = json,
            Endpoint = endpoint,
            P256dh = p256dh,
            Auth = auth,
            PublicKeyBytes = publicKeyBytes,
            AuthBytes = authBytes,
            UserAgentKey = uaKey,
        };
    }

    /// <summary>
    /// Independent RFC 8291 / RFC 8188 <c>aes128gcm</c> decryptor acting as the browser user agent / push receiver.
    /// </summary>
    public static byte[] DecryptAes128Gcm(
        ReadOnlySpan<byte> encryptedBody,
        ECDiffieHellman uaPrivateKey,
        ReadOnlySpan<byte> uaPublicKey,
        ReadOnlySpan<byte> authSecret
    )
    {
        // Header: salt(16) || rs(4) || idlen(1) || keyid(idlen)
        var salt = encryptedBody[..16];
        var recordSize = BinaryPrimitives.ReadUInt32BigEndian(encryptedBody.Slice(16, 4));
        var idLen = encryptedBody[20];
        idLen.Should().Be(65);
        recordSize.Should().BeGreaterThanOrEqualTo(4096u);

        var asPublicKey = encryptedBody.Slice(21, 65);
        asPublicKey[0].Should().Be(0x04);

        var ciphertextWithTag = encryptedBody[86..];
        recordSize.Should().BeGreaterThan((uint)ciphertextWithTag.Length);
        var ciphertext = ciphertextWithTag[..^16];
        var tag = ciphertextWithTag[^16..];

        using var asKey = ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = asPublicKey.Slice(1, 32).ToArray(), Y = asPublicKey.Slice(33, 32).ToArray() },
            }
        );

        var ecdhSecret = uaPrivateKey.DeriveRawSecretAgreement(asKey.PublicKey);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret.ToArray());

        byte[] keyInfo = [.. "WebPush: info\0"u8, .. uaPublicKey, .. asPublicKey];
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt.ToArray());
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        var paddedPlaintext = new byte[ciphertext.Length];
        using var aesGcm = new AesGcm(cek, 16);
        aesGcm.Decrypt(nonce, ciphertext, tag, paddedPlaintext);

        // Strip trailing 0x00 padding then the 0x02 final-record delimiter (RFC 8188 Section 2).
        var end = paddedPlaintext.Length - 1;

        while (end >= 0 && paddedPlaintext[end] == 0x00)
        {
            end--;
        }

        end.Should().BeGreaterThanOrEqualTo(0);
        paddedPlaintext[end].Should().Be(0x02);

        return paddedPlaintext[..end];
    }

    public static void VerifyVapidAuthorization(
        string? authorizationHeader,
        VapidKeyPair keyPair,
        string expectedAudience,
        string expectedSubject,
        DateTimeOffset expectedNow,
        TimeSpan expectedLifetime
    )
    {
        authorizationHeader.Should().NotBeNullOrWhiteSpace();
        authorizationHeader!.Should().StartWith("vapid t=");

        var parts = authorizationHeader["vapid ".Length..].Split(", ", StringSplitOptions.TrimEntries);
        parts.Should().HaveCount(2);
        parts[0].Should().StartWith("t=");
        parts[1].Should().StartWith("k=");

        var jwt = parts[0][2..];
        var k = parts[1][2..];
        k.Should().Be(keyPair.PublicKey);

        var jwtParts = jwt.Split('.');
        jwtParts.Should().HaveCount(3);

        var headerBytes = Base64Url.DecodeFromChars(jwtParts[0]);
        using var headerDoc = JsonDocument.Parse(headerBytes);
        headerDoc.RootElement.GetProperty("typ").GetString().Should().Be("JWT");
        headerDoc.RootElement.GetProperty("alg").GetString().Should().Be("ES256");

        var payloadBytes = Base64Url.DecodeFromChars(jwtParts[1]);
        using var payloadDoc = JsonDocument.Parse(payloadBytes);
        payloadDoc.RootElement.GetProperty("aud").GetString().Should().Be(expectedAudience);
        payloadDoc.RootElement.GetProperty("sub").GetString().Should().Be(expectedSubject);
        payloadDoc
            .RootElement.GetProperty("exp")
            .GetInt64()
            .Should()
            .Be((expectedNow + expectedLifetime).ToUnixTimeSeconds());

        var signature = Base64Url.DecodeFromChars(jwtParts[2]);
        var signingInput = Encoding.ASCII.GetBytes($"{jwtParts[0]}.{jwtParts[1]}");

        using var verifier = ECDsa.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = keyPair.PublicKeyBytes[1..33], Y = keyPair.PublicKeyBytes[33..65] },
            }
        );

        verifier.VerifyData(signingInput, signature, HashAlgorithmName.SHA256).Should().BeTrue();
    }

    public static ServiceProvider CreateServiceProvider(
        FakeWebPushHttpHandler handler,
        VapidKeyPair? keyPair = null,
        Action<WebPushOptions>? configureOptions = null,
        Action<HttpStandardResilienceOptions>? configureResilience = null,
        FakeTimeProvider? timeProvider = null,
        RecordingLoggerProvider? loggerProvider = null
    )
    {
        var keys = keyPair ?? CreateVapidKeyPair();
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);

            if (loggerProvider is not null)
            {
                builder.AddProvider(loggerProvider);
            }
        });

        if (timeProvider is not null)
        {
            services.AddSingleton<TimeProvider>(timeProvider);
        }

        SetupWebPushNotifications.AddWebPushCore(
            services,
            name: null,
            (s, n) =>
                s.Configure<WebPushOptions, WebPushOptionsValidator>(
                    o =>
                    {
                        o.Subject = "mailto:ops@example.com";
                        o.PublicKey = keys.PublicKey;
                        o.PrivateKey = keys.PrivateKey;
                        configureOptions?.Invoke(o);
                    },
                    n
                ),
            configureClient: null,
            configureResilience: resilience =>
            {
                // Keep retries instant in unit tests so no test performs a real backoff wait.
                resilience.Retry.Delay = TimeSpan.Zero;
                resilience.Retry.UseJitter = false;
                configureResilience?.Invoke(resilience);
            },
            primaryHandlerFactory: _ => handler
        );

        return services.BuildServiceProvider();
    }
}

internal sealed class FakeWebPushHttpHandler(
    Func<WebPushTestRig.CapturedRequest, CancellationToken, Task<HttpResponseMessage>> responder
) : HttpMessageHandler
{
    public FakeWebPushHttpHandler(Func<WebPushTestRig.CapturedRequest, HttpResponseMessage> responder)
        : this(
            (req, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                return Task.FromResult(responder(req));
            }
        ) { }

    public ConcurrentQueue<WebPushTestRig.CapturedRequest> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var body = request.Content is null
            ? []
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

        var captured = new WebPushTestRig.CapturedRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.TryGetValues("Authorization", out var authValues) ? authValues.FirstOrDefault() : null,
            request.Headers.TryGetValues("TTL", out var ttlValues) ? ttlValues.FirstOrDefault() : null,
            request.Headers.TryGetValues("Urgency", out var urgencyValues) ? urgencyValues.FirstOrDefault() : null,
            request.Headers.TryGetValues("Topic", out var topicValues) ? topicValues.FirstOrDefault() : null,
            request.Content?.Headers.ContentType?.MediaType,
            request.Content?.Headers.ContentEncoding.FirstOrDefault(),
            body
        );

        Requests.Enqueue(captured);

        return await responder(captured, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName)
    {
        return new RecordingLogger(categoryName, Lines);
    }

    public void Dispose() { }

    private sealed class RecordingLogger(string categoryName, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull
        {
            lines.Enqueue($"[SCOPE:{categoryName}] {state}");

            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var message = formatter(state, exception);
            var line = exception is null
                ? $"[{logLevel}:{categoryName}] {message}"
                : $"[{logLevel}:{categoryName}] {message} | {exception}";

            lines.Enqueue(line);
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }
}
