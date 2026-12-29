// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Authentication;

/// <summary>
/// What the autonomous and the enlisted challenge paths share: validation, secret generation, and hashing. Only where
/// the write runs differs between them.
/// </summary>
internal static class ChallengeRequests
{
    public static SecretKeyRing CreateKeyRing(ChallengeOptions options) =>
        new(options.ActiveKeyId, options.Pepper, options.PreviousPeppers);

    public static (ChallengeStoreCreateRequest Create, string Secret) PrepareIssue(
        ChallengeIssueRequest request,
        ChallengeOptions options,
        IGuidGenerator guidGenerator
    )
    {
        Argument.IsNotNull(request);
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Required(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        PortableField.Optional(request.SubjectId, ChallengeFieldLimits.SubjectIdMaxLength, nameof(request.SubjectId));

        var keyRing = CreateKeyRing(options);

        var ttl = request.TimeToLive ?? options.DefaultTimeToLive;
        Argument.IsPositive(ttl, paramName: nameof(request.TimeToLive));
        ttl = SqlPortable.Truncate(ttl);

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Challenge TimeToLive must be at least 1 microsecond."
            );
        }

        var maxAttempts = request.MaxAttempts ?? options.DefaultMaxAttempts;
        Argument.IsPositive(maxAttempts, paramName: nameof(request.MaxAttempts));

        var challengeId = guidGenerator.Create();
        string rawSecret;
        string exposedSecret;

        if (request.SecretKind == ChallengeSecretKind.OpaqueToken)
        {
            var byteLength = request.SecretLength ?? options.DefaultOpaqueTokenByteLength;
            Argument.IsGreaterThanOrEqualTo(byteLength, 16, paramName: nameof(request.SecretLength));
            Argument.IsLessThanOrEqualTo(byteLength, 64, paramName: nameof(request.SecretLength));
            var randomBytes = RandomNumberGenerator.GetBytes(byteLength);
            rawSecret = Base64Url.EncodeToString(randomBytes);
            exposedSecret = $"{challengeId:N}.{rawSecret}";
        }
        else
        {
            var digits = request.SecretLength ?? options.DefaultNumericCodeLength;
            Argument.IsGreaterThanOrEqualTo(digits, 4, paramName: nameof(request.SecretLength));
            Argument.IsLessThanOrEqualTo(digits, 12, paramName: nameof(request.SecretLength));
            rawSecret = _GenerateNumericCode(digits);
            exposedSecret = rawSecret;
        }

        var input = SecretKeyRing.BuildChallengeInput(challengeId, request.Purpose, rawSecret);
        var hash = keyRing.ComputeHmacSha256(keyRing.ActiveKeyId, input);

        var create = new ChallengeStoreCreateRequest
        {
            ChallengeId = challengeId,
            TenantId = request.TenantId,
            Purpose = request.Purpose,
            Target = request.Target,
            SubjectId = request.SubjectId,
            SecretHash = hash,
            KeyId = keyRing.ActiveKeyId,
            TimeToLive = ttl,
            MaxAttempts = maxAttempts,
            InvalidateExistingForTarget = request.InvalidateExistingForTarget,
            Metadata = request.Metadata,
        };

        return (create, exposedSecret);
    }

    public static ChallengeIssued ToIssued(ChallengeRecord record, string secret)
    {
        return new ChallengeIssued
        {
            ChallengeId = record.ChallengeId,
            Secret = secret,
            Purpose = record.Purpose,
            Target = record.Target,
            TenantId = record.TenantId,
            SubjectId = record.SubjectId,
            ExpiresAt = record.ExpiresAt,
            MaxAttempts = record.MaxAttempts,
        };
    }

    public static TimeSpan ValidateReplayMarkerWindow(TimeSpan window, string paramName = "window")
    {
        Argument.IsPositive(window, paramName: paramName);
        var truncated = SqlPortable.Truncate(window);

        if (truncated <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, "Replay marker window must be at least 1 microsecond.");
        }

        return truncated;
    }

    public static void ValidateRevokeByTarget(string purpose, string target, string? tenantId)
    {
        PortableField.Required(purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(purpose));
        PortableField.Required(target, ChallengeFieldLimits.TargetMaxLength, nameof(target));
        PortableField.Optional(tenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(tenantId));
    }

    public static void ValidateRevokeBySubject(string purpose, string subjectId, string? tenantId)
    {
        PortableField.Required(purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(purpose));
        PortableField.Required(subjectId, ChallengeFieldLimits.SubjectIdMaxLength, nameof(subjectId));
        PortableField.Optional(tenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(tenantId));
    }

    private static string _GenerateNumericCode(int digits)
    {
        return string.Create(digits, digits, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = (char)('0' + RandomNumberGenerator.GetInt32(0, 10));
            }
        });
    }
}
