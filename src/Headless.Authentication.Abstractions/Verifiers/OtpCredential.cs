// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for verifying an out-of-band one-time passcode challenge.</summary>
public sealed record OtpCredential
{
    /// <summary>Challenge identifier when known; when <see langword="null"/>, <see cref="Target"/> is used instead.</summary>
    public Guid? ChallengeId { get; init; }

    /// <summary>Purpose binding (defaults to <see cref="ChallengePurpose.SignInOtp"/>).</summary>
    public string Purpose { get; init; } = ChallengePurpose.SignInOtp;

    /// <summary>Target identifier (email or phone) used when <see cref="ChallengeId"/> is omitted.</summary>
    public string? Target { get; init; }

    /// <summary>Plaintext passcode submitted by the caller.</summary>
    public required string Code { get; init; }

    /// <summary>Optional delivery channel method name (e.g., <c>email</c> or <c>sms</c>) added alongside <c>otp</c>.</summary>
    public string? ChannelMethod { get; init; }

    /// <summary>
    /// The subject's current security stamp, required when the challenge was issued with
    /// <see cref="ChallengeIssueRequest.SubjectStamp"/>. A blank, padded, or over-long value throws <see cref="ArgumentException"/>.
    /// </summary>
    public string? SubjectStamp { get; init; }
}
