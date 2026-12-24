// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Cryptography;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.PushNotifications.WebPush.Internal;

namespace Headless.PushNotifications.WebPush;

/// <summary>
/// Configuration options for the standard Web Push (VAPID / RFC 8292 / RFC 8291 / RFC 8030) provider.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class WebPushOptions
{
    /// <summary>
    /// The canonical configuration section path for Web Push options (<c>Headless:PushNotifications:WebPush</c>).
    /// Default registrations bind this section; named registrations bind
    /// <c>Headless:PushNotifications:WebPush:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:PushNotifications:WebPush";

    /// <summary>
    /// Gets or sets the VAPID <c>sub</c> claim identifying the application server operator: a <c>mailto:</c> or
    /// <c>https:</c> URI (RFC 8292 Section 2.1).
    /// </summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base64url-encoded 65-byte uncompressed NIST P-256 VAPID public key
    /// (<c>0x04 || X(32) || Y(32)</c>).
    /// </summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base64url-encoded 32-byte NIST P-256 VAPID private scalar.
    /// </summary>
    /// <remarks>Contains sensitive private key data; do not log or serialize it.</remarks>
    [JsonIgnore]
    public string PrivateKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the default RFC 8030 <c>TTL</c> header applied when a <see cref="PushNotificationRequest"/>
    /// leaves <see cref="PushNotificationRequest.TimeToLive"/> <see langword="null"/>. Defaults to 24 hours.
    /// Valid range: 0 to 28 days.
    /// </summary>
    public TimeSpan DefaultTimeToLive { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets the default RFC 8030 <c>Urgency</c> header applied when a <see cref="PushNotificationRequest"/>
    /// leaves <see cref="PushNotificationRequest.Priority"/> <see langword="null"/>. Defaults to
    /// <see cref="WebPushUrgency.Normal"/>.
    /// </summary>
    public WebPushUrgency DefaultUrgency { get; set; } = WebPushUrgency.Normal;

    /// <summary>
    /// Gets or sets the lifetime of minted VAPID JWT tokens (<c>exp</c> claim). Defaults to 12 hours.
    /// Valid range: 1 minute to 24 hours (RFC 8292 Section 2 caps VAPID token lifetimes at 24 hours).
    /// </summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    /// Gets or sets the maximum number of requests a multicast send has in flight at once. Defaults to 100.
    /// Valid range: 1-1000.
    /// </summary>
    public int MaxConcurrency { get; set; } = 100;

    /// <summary>
    /// Gets or sets the optional web proxy the underlying HTTP handler routes Web Push requests through.
    /// Defaults to <see langword="null"/>, which connects directly.
    /// </summary>
    [JsonIgnore]
    public IWebProxy? Proxy { get; set; }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"WebPushOptions {{ Subject = {Subject}, PublicKey = [REDACTED], PrivateKey = [REDACTED], DefaultTimeToLive = {DefaultTimeToLive}, DefaultUrgency = {DefaultUrgency}, TokenLifetime = {TokenLifetime}, MaxConcurrency = {MaxConcurrency}, Proxy = {(Proxy is null ? "none" : "configured")} }}";
    }
}

/// <summary>
/// Specifies the RFC 8030 Section 5.3 <c>Urgency</c> header value for a Web Push message.
/// </summary>
[PublicAPI]
public enum WebPushUrgency
{
    /// <summary>Maps to <c>very-low</c>. Suitable for messages that can wait for power and network.</summary>
    VeryLow = 0,

    /// <summary>Maps to <c>low</c>. Suitable for non-urgent updates.</summary>
    Low = 1,

    /// <summary>Maps to <c>normal</c>. The RFC 8030 default.</summary>
    Normal = 2,

    /// <summary>Maps to <c>high</c>. Delivers immediately even when the device is in low-power mode.</summary>
    High = 3,
}

/// <summary>
/// FluentValidation validator for <see cref="WebPushOptions"/>. Never includes property values in error messages so
/// neither the VAPID private key nor public key can reach <c>OptionsValidationException</c>.
/// </summary>
internal sealed class WebPushOptionsValidator : AbstractValidator<WebPushOptions>
{
    private const int _UncompressedP256PublicKeyLength = 65;
    private const int _P256PrivateKeyLength = 32;
    private const byte _UncompressedPointPrefix = 0x04;
    private static readonly TimeSpan _MinTokenLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _MaxTokenLifetime = TimeSpan.FromHours(24);
    private static readonly byte[] _PairCheckPayload = "headless-vapid-pair-check"u8.ToArray();

    public WebPushOptionsValidator()
    {
        RuleFor(x => x.Subject)
            .NotEmpty()
            .WithMessage("WebPush Subject must be provided.")
            .Must(_IsValidSubject)
            .WithMessage("WebPush Subject must be a valid mailto: or https: URI.");

        RuleFor(x => x.PublicKey)
            .NotEmpty()
            .WithMessage("WebPush PublicKey must be provided.")
            .Must(_IsValidPublicKey)
            .WithMessage("WebPush PublicKey must be a base64url-encoded 65-byte uncompressed P-256 public key.");

        RuleFor(x => x.PrivateKey)
            .NotEmpty()
            .WithMessage("WebPush PrivateKey must be provided.")
            .Must(_IsValidPrivateKeyFormat)
            .WithMessage("WebPush PrivateKey must be a base64url-encoded 32-byte P-256 private key.");

        RuleFor(x => x)
            .Must(_KeyPairMatches)
            .When(x => _IsValidPublicKey(x.PublicKey) && _IsValidPrivateKeyFormat(x.PrivateKey))
            .OverridePropertyName(nameof(WebPushOptions.PrivateKey))
            .WithMessage("WebPush PrivateKey does not match PublicKey.");

        RuleFor(x => x.DefaultTimeToLive)
            .InclusiveBetween(TimeSpan.Zero, PushNotificationRequestValidation.MaxTimeToLive)
            .WithMessage("WebPush DefaultTimeToLive must be between 0 and 28 days.");

        RuleFor(x => x.DefaultUrgency)
            .IsInEnum()
            .WithMessage("WebPush DefaultUrgency must be VeryLow, Low, Normal, or High.");

        RuleFor(x => x.TokenLifetime)
            .InclusiveBetween(_MinTokenLifetime, _MaxTokenLifetime)
            .WithMessage("WebPush TokenLifetime must be between 1 minute and 24 hours.");

        RuleFor(x => x.MaxConcurrency)
            .InclusiveBetween(1, 1000)
            .WithMessage("WebPush MaxConcurrency must be between 1 and 1000.");
    }

    private static bool _IsValidSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return true; // NotEmpty reports this case.
        }

        if (subject.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (!Uri.TryCreate(subject, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(uri.Host);
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase))
        {
            var address = subject.AsSpan("mailto:".Length);
            var atIndex = address.IndexOf('@');

            return atIndex > 0 && atIndex < address.Length - 1 && address[(atIndex + 1)..].IndexOf('@') < 0;
        }

        return false;
    }

    private static bool _IsValidPublicKey(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey))
        {
            return true; // NotEmpty reports this case.
        }

        return TryParsePublicKey(publicKey, out _);
    }

    private static bool _IsValidPrivateKeyFormat(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            return true; // NotEmpty reports this case.
        }

        return WebPushBase64Url.TryDecode(privateKey, out var raw)
            && raw.Length == _P256PrivateKeyLength
            && raw.Any(static b => b != 0);
    }

    private static bool _KeyPairMatches(WebPushOptions options)
    {
        if (
            string.IsNullOrWhiteSpace(options.PublicKey)
            || string.IsNullOrWhiteSpace(options.PrivateKey)
            || !TryParsePublicKey(options.PublicKey, out var publicKeyBytes)
            || !WebPushBase64Url.TryDecode(options.PrivateKey, out var privateKeyBytes)
            || privateKeyBytes.Length != _P256PrivateKeyLength
        )
        {
            return true;
        }

        try
        {
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privateKeyBytes,
                Q = new ECPoint { X = publicKeyBytes[1..33], Y = publicKeyBytes[33..65] },
            };

            using var signer = ECDsa.Create(parameters);
            var signature = signer.SignData(_PairCheckPayload, HashAlgorithmName.SHA256);

            using var verifier = ECDsa.Create(
                new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = publicKeyBytes[1..33], Y = publicKeyBytes[33..65] },
                }
            );

            return verifier.VerifyData(_PairCheckPayload, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static bool TryParsePublicKey(string publicKey, out byte[] raw)
    {
        if (
            !WebPushBase64Url.TryDecode(publicKey, out raw)
            || raw.Length != _UncompressedP256PublicKeyLength
            || raw[0] != _UncompressedPointPrefix
        )
        {
            raw = [];

            return false;
        }

        try
        {
            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = raw[1..33], Y = raw[33..65] },
            };

            using var key = ECDsa.Create(parameters);
            key.ExportParameters(includePrivateParameters: false);

            return true;
        }
        catch (CryptographicException)
        {
            raw = [];

            return false;
        }
        catch (ArgumentException)
        {
            raw = [];

            return false;
        }
    }
}
