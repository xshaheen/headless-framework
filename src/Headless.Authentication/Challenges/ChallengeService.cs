// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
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
        if (!_TryParseOpaqueToken(purpose, token, tenantId, expectedTarget, out var challengeId, out var rawSecret))
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
        }

        return VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challengeId,
                Purpose = purpose,
                Secret = rawSecret,
                TenantId = tenantId,
                ExpectedTarget = expectedTarget,
            },
            cancellationToken
        );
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
        if (!_TryParseOpaqueToken(purpose, token, tenantId, expectedTarget, out var challengeId, out var rawSecret))
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
        }

        return PeekAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challengeId,
                Purpose = purpose,
                Secret = rawSecret,
                TenantId = tenantId,
                ExpectedTarget = expectedTarget,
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
        PortableField.Required(request.Purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(request.Purpose));
        PortableField.Required(request.Target, ChallengeFieldLimits.TargetMaxLength, nameof(request.Target));
        PortableField.Optional(request.TenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(request.TenantId));

        if (string.IsNullOrWhiteSpace(request.Secret) || request.Secret.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
        }

        var keyRing = ChallengeRequests.CreateKeyRing(_optionsMonitor.CurrentValue);

        return _store.VerifyAndConsumeByTargetAsync(
            request.Purpose,
            request.Target,
            request.TenantId,
            (challengeId, keyId) =>
            {
                var input = SecretKeyRing.BuildChallengeInput(challengeId, request.Purpose, request.Secret);

                return keyRing.TryComputeHmacSha256(keyId, input, out var exact)
                    ? [exact]
                    : keyRing.ComputeAllCandidateHmacSha256(input);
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
        string purpose,
        string token,
        string? tenantId,
        string? expectedTarget,
        out Guid challengeId,
        out string rawSecret
    )
    {
        PortableField.Required(purpose, ChallengeFieldLimits.PurposeMaxLength, nameof(purpose));
        PortableField.Optional(tenantId, ChallengeFieldLimits.TenantIdMaxLength, nameof(tenantId));
        PortableField.Optional(expectedTarget, ChallengeFieldLimits.TargetMaxLength, nameof(expectedTarget));

        challengeId = Guid.Empty;
        rawSecret = string.Empty;

        if (string.IsNullOrWhiteSpace(token) || token.Length > ChallengeFieldLimits.SecretMaxLength)
        {
            return false;
        }

        var dotIndex = token.IndexOf('.', StringComparison.Ordinal);

        if (
            dotIndex <= 0
            || dotIndex >= token.Length - 1
            || !Guid.TryParseExact(token.AsSpan(0, dotIndex), "N", out challengeId)
            || challengeId == Guid.Empty
        )
        {
            return false;
        }

        rawSecret = token[(dotIndex + 1)..];
        return true;
    }
}
