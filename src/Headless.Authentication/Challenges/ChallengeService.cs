// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class ChallengeService(
    IChallengeStore store,
    IGuidGenerator guidGenerator,
    IOptionsMonitor<ChallengeOptions> optionsMonitor
) : IChallengeService
{
    private readonly IChallengeStore _store = Argument.IsNotNull(store);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly IOptionsMonitor<ChallengeOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);

    public async Task<ChallengeIssued> IssueAsync(
        ChallengeIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        var (create, secret) = ChallengeRequests.PrepareIssue(request, _optionsMonitor.CurrentValue, _guidGenerator);
        var record = await _store.CreateAsync(create, cancellationToken).ConfigureAwait(false);

        return ChallengeRequests.ToIssued(record, secret);
    }

    public Task<ChallengeVerifyResult> VerifyAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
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
        var subjectStampHash = ChallengeRequests.HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        var keyRing = ChallengeRequests.CreateKeyRing(_optionsMonitor.CurrentValue);
        var input = SecretKeyRing.BuildChallengeInput(request.ChallengeId, request.Purpose, request.Secret);
        var candidateHashes = keyRing.ComputeAllCandidateHmacSha256(input);

        return _store.VerifyAndConsumeAsync(
            new ChallengeStoreVerifyRequest
            {
                ChallengeId = request.ChallengeId,
                Purpose = request.Purpose,
                CandidateHashes = candidateHashes,
                TenantId = request.TenantId,
                ExpectedTarget = request.ExpectedTarget,
                SubjectStampHash = subjectStampHash,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        string? expectedTarget = null,
        CancellationToken cancellationToken = default
    )
    {
        return VerifyOpaqueTokenAsync(
            new ChallengeVerifyOpaqueTokenRequest
            {
                Purpose = purpose,
                Token = token,
                TenantId = tenantId,
                ExpectedTarget = expectedTarget,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        return _TryParseOpaqueToken(request, out var parsed)
            ? VerifyAsync(parsed, cancellationToken)
            : Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
    }

    public Task<ChallengeVerifyResult> PeekAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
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
        var subjectStampHash = ChallengeRequests.HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        var keyRing = ChallengeRequests.CreateKeyRing(_optionsMonitor.CurrentValue);
        var input = SecretKeyRing.BuildChallengeInput(request.ChallengeId, request.Purpose, request.Secret);
        var candidateHashes = keyRing.ComputeAllCandidateHmacSha256(input);

        return _store.PeekAsync(
            new ChallengeStoreVerifyRequest
            {
                ChallengeId = request.ChallengeId,
                Purpose = request.Purpose,
                CandidateHashes = candidateHashes,
                TenantId = request.TenantId,
                ExpectedTarget = request.ExpectedTarget,
                SubjectStampHash = subjectStampHash,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> PeekOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        string? expectedTarget = null,
        CancellationToken cancellationToken = default
    )
    {
        return PeekOpaqueTokenAsync(
            new ChallengeVerifyOpaqueTokenRequest
            {
                Purpose = purpose,
                Token = token,
                TenantId = tenantId,
                ExpectedTarget = expectedTarget,
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> PeekOpaqueTokenAsync(
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        return _TryParseOpaqueToken(request, out var parsed)
            ? PeekAsync(parsed, cancellationToken)
            : Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
    }

    public Task<ChallengeVerifyResult> VerifyByTargetAsync(
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Required(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        var subjectStampHash = ChallengeRequests.HashSubjectStamp(request.SubjectStamp, nameof(request.SubjectStamp));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        var keyRing = ChallengeRequests.CreateKeyRing(_optionsMonitor.CurrentValue);

        return _store.VerifyAndConsumeByTargetAsync(
            new ChallengeStoreVerifyByTargetRequest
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
        ChallengeRequests.ValidateRevokeByTarget(purpose, target, tenantId);

        return _store.RevokeByTargetAsync(purpose, target, tenantId, cancellationToken);
    }

    public Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        ChallengeRequests.ValidateRevokeBySubject(purpose, subjectId, tenantId);

        return _store.RevokeBySubjectAsync(purpose, subjectId, tenantId, cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(batchSize);

        var retention = SqlPortable.Truncate(_optionsMonitor.CurrentValue.ConsumedRetention);
        return _store.PurgeExpiredAsync(retention, batchSize, cancellationToken);
    }

    private static bool _TryParseOpaqueToken(
        ChallengeVerifyOpaqueTokenRequest request,
        [NotNullWhen(true)] out ChallengeVerifyRequest? parsed
    )
    {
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
}
