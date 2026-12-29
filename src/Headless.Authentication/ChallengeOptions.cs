// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Hosting;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures purpose-bound verification challenges (OTPs, magic links, invitations, and contact verification).</summary>
public sealed class ChallengeOptions
{
    /// <summary>Default lifetime of newly issued challenges. Defaults to 10 minutes.</summary>
    public TimeSpan DefaultTimeToLive { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Default maximum verification attempts per challenge. Defaults to 5.</summary>
    public int DefaultMaxAttempts { get; set; } = 5;

    /// <summary>Default digit count for numeric OTP codes. Defaults to 6.</summary>
    public int DefaultNumericCodeLength { get; set; } = 6;

    /// <summary>Default random byte length for opaque tokens (magic links, invitations). Defaults to 32 bytes.</summary>
    public int DefaultOpaqueTokenByteLength { get; set; } = 32;

    /// <summary>
    /// How long consumed, revoked, or expired challenges are retained before <see cref="IChallengeService.PurgeExpiredAsync"/>
    /// deletes them (useful for security auditing). Defaults to <see cref="TimeSpan.Zero"/> (eligible immediately).
    /// </summary>
    public TimeSpan ConsumedRetention { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Gets the bounded-batch draining limits applied by
    /// <see cref="IAuthenticationRetentionPurger.PurgeChallengesAsync"/> and the <c>authentication.challenges</c>
    /// retention target.
    /// </summary>
    public RetentionBatchOptions Retention { get; } = new();

    /// <summary>Identifier of the active HMAC pepper key. Defaults to <c>"v1"</c>.</summary>
    public string ActiveKeyId { get; set; } = "v1";

    /// <summary>
    /// Active server-side pepper used to compute challenge HMAC digests. Must be at least 32 characters of high-entropy
    /// secret material. Required.
    /// </summary>
    public string Pepper { get; set; } = string.Empty;

    /// <summary>
    /// Optional previous pepper keys keyed by key id, kept readable during zero-downtime key rotation.
    /// </summary>
    public Dictionary<string, string> PreviousPeppers { get; set; } = [with(StringComparer.Ordinal)];
}

internal sealed class ChallengeOptionsValidator : AbstractValidator<ChallengeOptions>
{
    public ChallengeOptionsValidator()
    {
        RuleFor(x => x.DefaultTimeToLive)
            .GreaterThanOrEqualTo(TimeSpan.FromMicroseconds(1))
            .LessThanOrEqualTo(TimeSpan.FromDays(30));
        RuleFor(x => x.DefaultMaxAttempts).InclusiveBetween(1, 100);
        RuleFor(x => x.DefaultNumericCodeLength).InclusiveBetween(4, 12);
        RuleFor(x => x.DefaultOpaqueTokenByteLength).InclusiveBetween(16, 64);
        RuleFor(x => x.ConsumedRetention)
            .GreaterThanOrEqualTo(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow);
        RuleFor(x => x.Retention).NotNull().SetValidator(new RetentionBatchOptionsValidator());
        RuleFor(x => x.ActiveKeyId)
            .NotEmpty()
            .MaximumLength(ChallengeFieldLimits.KeyIdMaxLength)
            .Must(static id =>
                PortableField.IsValid(id, ChallengeFieldLimits.KeyIdMaxLength)
                && !id.Contains('.', StringComparison.Ordinal)
            )
            .WithMessage(
                "ActiveKeyId must be portable key text without leading/trailing whitespace, NUL, unpaired surrogates, or '.'."
            );
        RuleFor(x => x.Pepper)
            .NotEmpty()
            .MinimumLength(32)
            .WithMessage("ChallengeOptions.Pepper must be at least 32 characters.");
        RuleFor(x => x.PreviousPeppers).NotNull();
        RuleForEach(x => x.PreviousPeppers)
            .Must(
                (options, kvp) =>
                    PortableField.IsValid(kvp.Key, ChallengeFieldLimits.KeyIdMaxLength)
                    && !kvp.Key.Contains('.', StringComparison.Ordinal)
                    && !string.Equals(kvp.Key, options.ActiveKeyId, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(kvp.Value)
                    && kvp.Value.Length >= 32
            )
            .WithMessage(
                "Each PreviousPeppers entry must have a distinct portable key id without '.' and a secret of at least 32 characters."
            );
    }
}
