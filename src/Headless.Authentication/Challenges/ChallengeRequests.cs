// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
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
        var subjectStampHash = HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        Argument.IsTrue(
            !request.InvalidateExistingForSubject || request.SubjectId is not null,
            "InvalidateExistingForSubject requires a SubjectId.",
            nameof(request)
        );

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
            SubjectStampHash = subjectStampHash,
            SecretHash = hash,
            KeyId = keyRing.ActiveKeyId,
            TimeToLive = ttl,
            MaxAttempts = maxAttempts,
            InvalidateExistingForTarget = request.InvalidateExistingForTarget,
            InvalidateExistingForSubject = request.InvalidateExistingForSubject,
            Metadata = request.Metadata,
        };

        return (create, exposedSecret);
    }

    /// <summary>
    /// Validates a verify request and computes its candidate digests, or returns <see langword="null"/> for a secret that
    /// cannot match any challenge, which the caller answers with <see cref="ChallengeVerifyFailureReason.InvalidSecret"/>
    /// without touching the store.
    /// </summary>
    public static ChallengeStoreVerifyRequest? PrepareVerify(ChallengeVerifyRequest request, ChallengeOptions options)
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.ChallengeId);
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        PortableField.Optional(
            request.ExpectedTarget,
            ChallengeFieldLimits.TargetMaxLength,
            nameof(request.ExpectedTarget)
        );
        var subjectStampHash = HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        if (!_IsPlausibleSecret(request.Secret))
        {
            return null;
        }

        var keyRing = CreateKeyRing(options);
        var input = SecretKeyRing.BuildChallengeInput(request.ChallengeId, request.Purpose, request.Secret);

        return new ChallengeStoreVerifyRequest
        {
            ChallengeId = request.ChallengeId,
            Purpose = request.Purpose,
            CandidateHashes = keyRing.ComputeAllCandidateHmacSha256(input),
            TenantId = request.TenantId,
            ExpectedTarget = request.ExpectedTarget,
            SubjectStampHash = subjectStampHash,
        };
    }

    /// <summary>
    /// Validates a verify-by-target request, or returns <see langword="null"/> for a secret that cannot match any
    /// challenge, as <see cref="PrepareVerify"/> does.
    /// </summary>
    public static ChallengeStoreVerifyByTargetRequest? PrepareVerifyByTarget(
        ChallengeVerifyByTargetRequest request,
        ChallengeOptions options
    )
    {
        Argument.IsNotNull(request);
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Required(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        var subjectStampHash = HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        if (!_IsPlausibleSecret(request.Secret))
        {
            return null;
        }

        var keyRing = CreateKeyRing(options);

        return new ChallengeStoreVerifyByTargetRequest
        {
            Purpose = request.Purpose,
            Target = request.Target,
            TenantId = request.TenantId,
            SubjectStampHash = subjectStampHash,
            ComputeCandidateHashes = (challengeId, keyId) =>
            {
                var input = SecretKeyRing.BuildChallengeInput(challengeId, request.Purpose, request.Secret);

                return keyRing.TryComputeHmacSha256(keyId, input, out var exact)
                    ? [exact]
                    : keyRing.ComputeAllCandidateHmacSha256(input);
            },
        };
    }

    /// <summary>
    /// Validates an opaque-token request and splits the token into its challenge id and secret. Returns
    /// <see langword="false"/> for a malformed token, which the caller answers with
    /// <see cref="ChallengeVerifyFailureReason.NotFound"/>.
    /// </summary>
    public static bool TryParseOpaqueToken(
        ChallengeVerifyOpaqueTokenRequest request,
        [NotNullWhen(true)] out ChallengeVerifyRequest? parsed
    )
    {
        Argument.IsNotNull(request);
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        PortableField.Optional(
            request.ExpectedTarget,
            ChallengeFieldLimits.TargetMaxLength,
            nameof(request.ExpectedTarget)
        );
        PortableField.Optional(
            request.SubjectStamp,
            ChallengeFieldLimits.SubjectStampMaxLength,
            nameof(request.SubjectStamp)
        );

        parsed = null;
        var token = request.Token;

        if (string.IsNullOrWhiteSpace(token) || token.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return false;
        }

        var dotIndex = token.IndexOf('.', StringComparison.Ordinal);

        if (
            dotIndex <= 0
            || dotIndex >= token.Length - 1
            || !Guid.TryParseExact(token.AsSpan(0, dotIndex), "N", out var challengeId)
            || challengeId == Guid.Empty
        )
        {
            return false;
        }

        parsed = new ChallengeVerifyRequest
        {
            ChallengeId = challengeId,
            Purpose = request.Purpose,
            Secret = token[(dotIndex + 1)..],
            TenantId = request.TenantId,
            ExpectedTarget = request.ExpectedTarget,
            SubjectStamp = request.SubjectStamp,
        };

        return true;
    }

    public static void ValidateListQuery(ChallengeListQuery query)
    {
        Argument.IsNotNull(query);
        PortableField.Required(query.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(query.Purpose));
        PortableField.Optional(query.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(query.TenantId));
        _ValidateSubjectIds(query.SubjectIds, ChallengeFieldLimits.ListSubjectIdsMaxCount, nameof(query));

        Argument.IsPositiveOrZero(query.Offset, paramName: nameof(query.Offset));
        Argument.IsPositive(query.Limit, paramName: nameof(query.Limit));
        Argument.IsLessThanOrEqualTo(query.Limit, ChallengeFieldLimits.ListLimitMax, paramName: nameof(query.Limit));
    }

    public static void ValidateDeleteRequest(ChallengeDeleteRequest request)
    {
        Argument.IsNotNull(request);
        PortableField.Optional(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        _ValidateSubjectIds(request.SubjectIds, ChallengeFieldLimits.DeleteSubjectIdsMaxCount, nameof(request));
    }

    private static void _ValidateSubjectIds(
        IReadOnlyCollection<string> subjectIds,
        int maxCount,
        string requestParamName
    )
    {
        Argument.IsNotNull(subjectIds, paramName: nameof(ChallengeDeleteRequest.SubjectIds));
        Argument.IsTrue(subjectIds.Count > 0, "SubjectIds must name at least one subject.", requestParamName);
        Argument.IsTrue(
            subjectIds.Count <= maxCount,
            $"SubjectIds can name at most {maxCount} subjects.",
            requestParamName
        );

        var seen = new HashSet<string>(subjectIds.Count, StringComparer.Ordinal);

        foreach (var subjectId in subjectIds)
        {
            PortableField.Required(
                subjectId,
                ChallengeFieldLimits.SubjectIdMaxLength,
                nameof(ChallengeDeleteRequest.SubjectIds)
            );

            // A repeat is a caller bug that would otherwise pass silently, as the store matches the set.
            Argument.IsTrue(seen.Add(subjectId), "SubjectIds must not repeat an id.", requestParamName);
        }
    }

    /// <summary>Validates and hashes a subject stamp; <see langword="null"/> stays <see langword="null"/>.</summary>
    /// <remarks>
    /// Stores keep only this hash because ASP.NET Core Identity uses the security stamp as the key of its own one-time
    /// codes, so a readable copy in the challenges table would let anyone who reads that table compute them.
    /// </remarks>
    public static ReadOnlyMemory<byte>? HashSubjectStamp(string? subjectStamp, string paramName)
    {
        PortableField.Optional(subjectStamp, ChallengeFieldLimits.SubjectStampMaxLength, paramName);

        if (subjectStamp is null)
        {
            // Not a conditional expression: its null would be a byte[], which converts to an empty hash, not to no hash.
            return null;
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(subjectStamp));
    }

    public static bool MatchesAny(ReadOnlySpan<byte> storedHash, IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes)
    {
        foreach (var candidate in candidateHashes)
        {
            if (CryptographicOperations.FixedTimeEquals(storedHash, candidate.Span))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An unbound challenge matches any stamp; a bound one needs the same stamp and refuses a missing one.</summary>
    public static bool MatchesStamp(byte[]? storedHash, ReadOnlyMemory<byte>? currentHash)
    {
        return storedHash is null
            || (currentHash is { } current && CryptographicOperations.FixedTimeEquals(storedHash, current.Span));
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

    private static bool _IsPlausibleSecret(string? secret) =>
        !string.IsNullOrWhiteSpace(secret) && secret.Length <= ChallengeFieldLimits.SecretMaxLength;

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
