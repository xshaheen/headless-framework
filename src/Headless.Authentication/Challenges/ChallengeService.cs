// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
        var verify = ChallengeRequests.PrepareVerify(request, _optionsMonitor.CurrentValue);

        return verify is null
            ? Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret))
            : _store.VerifyAndConsumeAsync(verify, cancellationToken);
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
        return ChallengeRequests.TryParseOpaqueToken(request, out var parsed)
            ? VerifyAsync(parsed, cancellationToken)
            : Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
    }

    public Task<ChallengeVerifyResult> PeekAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var verify = ChallengeRequests.PrepareVerify(request, _optionsMonitor.CurrentValue);

        return verify is null
            ? Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret))
            : _store.PeekAsync(verify, cancellationToken);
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
        return ChallengeRequests.TryParseOpaqueToken(request, out var parsed)
            ? PeekAsync(parsed, cancellationToken)
            : Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
    }

    public Task<ChallengeVerifyResult> VerifyByTargetAsync(
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var verify = ChallengeRequests.PrepareVerifyByTarget(request, _optionsMonitor.CurrentValue);

        return verify is null
            ? Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret))
            : _store.VerifyAndConsumeByTargetAsync(verify, cancellationToken);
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

    public Task<ChallengePage> ListForSubjectsAsync(
        ChallengeListQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ChallengeRequests.ValidateListQuery(query);

        return _store.ListForSubjectsAsync(query, cancellationToken);
    }

    public Task<int> DeleteForSubjectsAsync(
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ChallengeRequests.ValidateDeleteRequest(request);

        return _store.DeleteForSubjectsAsync(request, cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(batchSize);

        var retention = SqlPortable.Truncate(_optionsMonitor.CurrentValue.ConsumedRetention);
        return _store.PurgeExpiredAsync(retention, batchSize, cancellationToken);
    }
}
