// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class ChallengeService(
    IChallengeStore store,
    IGuidGenerator guidGenerator,
    IOptions<ChallengeOptions> optionsAccessor
) : IChallengeService
{
    private readonly IChallengeStore _store = Argument.IsNotNull(store);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly ChallengeOptions _options = Argument.IsNotNull(optionsAccessor).Value;
    private readonly SecretKeyRing _keyRing = new(
        optionsAccessor.Value.ActiveKeyId,
        optionsAccessor.Value.Pepper,
        optionsAccessor.Value.PreviousPeppers
    );

    public async Task<ChallengeIssued> IssueAsync(
        ChallengeIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        _ValidatePortableRequired(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        _ValidatePortableRequired(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        _ValidatePortableOptional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        _ValidatePortableOptional(
            request.SubjectId,
            ChallengeFieldLimits.SubjectIdMaxLength,
            nameof(request.SubjectId)
        );

        var ttl = request.TimeToLive ?? _options.DefaultTimeToLive;
        Argument.IsPositive(ttl, paramName: nameof(request.TimeToLive));
        ttl = SqlPortable.Truncate(ttl);

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Challenge TimeToLive must be at least 1 microsecond."
            );
        }

        var maxAttempts = request.MaxAttempts ?? _options.DefaultMaxAttempts;
        Argument.IsPositive(maxAttempts, paramName: nameof(request.MaxAttempts));

        var challengeId = _guidGenerator.Create();
        string rawSecret;
        string exposedSecret;

        if (request.SecretKind == ChallengeSecretKind.OpaqueToken)
        {
            var byteLength = request.SecretLength ?? _options.DefaultOpaqueTokenByteLength;
            Argument.IsGreaterThanOrEqualTo(byteLength, 16, paramName: nameof(request.SecretLength));
            Argument.IsLessThanOrEqualTo(byteLength, 64, paramName: nameof(request.SecretLength));
            var randomBytes = RandomNumberGenerator.GetBytes(byteLength);
            rawSecret = Base64Url.EncodeToString(randomBytes);
            exposedSecret = $"{challengeId:N}.{rawSecret}";
        }
        else
        {
            var digits = request.SecretLength ?? _options.DefaultNumericCodeLength;
            Argument.IsGreaterThanOrEqualTo(digits, 4, paramName: nameof(request.SecretLength));
            Argument.IsLessThanOrEqualTo(digits, 12, paramName: nameof(request.SecretLength));
            rawSecret = _GenerateNumericCode(digits);
            exposedSecret = rawSecret;
        }

        var input = SecretKeyRing.BuildChallengeInput(challengeId, request.Purpose, rawSecret);
        var hash = _keyRing.ComputeHmacSha256(_keyRing.ActiveKeyId, input);

        var record = await _store
            .CreateAsync(
                new ChallengeStoreCreateRequest
                {
                    ChallengeId = challengeId,
                    TenantId = request.TenantId,
                    Purpose = request.Purpose,
                    Target = request.Target,
                    SubjectId = request.SubjectId,
                    SecretHash = hash,
                    KeyId = _keyRing.ActiveKeyId,
                    TimeToLive = ttl,
                    MaxAttempts = maxAttempts,
                    InvalidateExistingForTarget = request.InvalidateExistingForTarget,
                    Metadata = request.Metadata,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new ChallengeIssued
        {
            ChallengeId = record.ChallengeId,
            Secret = exposedSecret,
            Purpose = record.Purpose,
            Target = record.Target,
            TenantId = record.TenantId,
            SubjectId = record.SubjectId,
            ExpiresAt = record.ExpiresAt,
            MaxAttempts = record.MaxAttempts,
        };
    }

    public Task<ChallengeVerifyResult> VerifyAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.ChallengeId);
        _ValidatePortableRequired(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        _ValidatePortableOptional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        var input = SecretKeyRing.BuildChallengeInput(request.ChallengeId, request.Purpose, request.Secret);
        var candidateHashes = _keyRing.ComputeAllCandidateHmacSha256(input);

        return _store.VerifyAndConsumeAsync(
            new ChallengeStoreVerifyRequest
            {
                ChallengeId = request.ChallengeId,
                Purpose = request.Purpose,
                CandidateHashes = candidateHashes,
                TenantId = request.TenantId,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        _ValidatePortableRequired(purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(purpose));
        _ValidatePortableOptional(tenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(tenantId));

        if (string.IsNullOrWhiteSpace(token) || token.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
        }

        var dotIndex = token.IndexOf('.', StringComparison.Ordinal);

        if (
            dotIndex <= 0
            || dotIndex >= token.Length - 1
            || !Guid.TryParseExact(token.AsSpan(0, dotIndex), "N", out var challengeId)
            || challengeId == Guid.Empty
        )
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
        }

        var rawSecret = token[(dotIndex + 1)..];

        return VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challengeId,
                Purpose = purpose,
                Secret = rawSecret,
                TenantId = tenantId,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyByTargetAsync(
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        _ValidatePortableRequired(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        _ValidatePortableRequired(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        _ValidatePortableOptional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        return _store.VerifyAndConsumeByTargetAsync(
            request.Purpose,
            request.Target,
            request.TenantId,
            (challengeId, keyId) =>
            {
                var input = SecretKeyRing.BuildChallengeInput(challengeId, request.Purpose, request.Secret);

                return _keyRing.TryComputeHmacSha256(keyId, input, out var exact)
                    ? [exact]
                    : _keyRing.ComputeAllCandidateHmacSha256(input);
            },
            cancellationToken
        );
    }

    public Task<int> RevokeByTargetAsync(
        string purpose,
        string target,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        _ValidatePortableRequired(purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(purpose));
        _ValidatePortableRequired(target, ChallengeFieldLimits.TargetMaxLength, nameof(target));
        _ValidatePortableOptional(tenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(tenantId));

        return _store.RevokeByTargetAsync(purpose, target, tenantId, cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(batchSize);

        return _store.PurgeExpiredAsync(batchSize, cancellationToken);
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

    private static void _ValidatePortableRequired(string value, int maxLength, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName: paramName);
        Argument.IsPortableKey(value, paramName: paramName);
        Argument.IsLessThanOrEqualTo(value.Length, maxLength, paramName: paramName);
    }

    private static void _ValidatePortableOptional(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            return;
        }

        Argument.IsNotNullOrWhiteSpace(value, paramName: paramName);
        Argument.IsPortableKey(value, paramName: paramName);
        Argument.IsLessThanOrEqualTo(value.Length, maxLength, paramName: paramName);
    }
}
