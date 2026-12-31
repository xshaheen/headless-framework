// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class SessionManager(
    ISessionStore store,
    IAccessTokenIssuer accessTokenIssuer,
    IGuidGenerator guidGenerator,
    IOptionsMonitor<SessionOptions> optionsMonitor,
    IEnumerable<ISessionRefreshValidator> refreshValidators,
    IEnumerable<ISessionLifecycleHook> lifecycleHooks,
    ILogger<SessionManager> logger
) : ISessionManager
{
    private readonly ISessionStore _store = Argument.IsNotNull(store);
    private readonly IAccessTokenIssuer _accessTokenIssuer = Argument.IsNotNull(accessTokenIssuer);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly IOptionsMonitor<SessionOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly IReadOnlyList<ISessionRefreshValidator> _refreshValidators =
    [
        .. Argument.IsNotNull(refreshValidators),
    ];
    private readonly IReadOnlyList<ISessionLifecycleHook> _lifecycleHooks = [.. Argument.IsNotNull(lifecycleHooks)];
    private readonly ILogger<SessionManager> _logger = Argument.IsNotNull(logger);

    public async Task<SessionIssued> IssueAsync(
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        if (request.AccessTokenLifetime is { } accessTokenLifetime)
        {
            Argument.IsPositive(accessTokenLifetime, paramName: nameof(request.AccessTokenLifetime));
        }

        var (create, keyRing) = SessionRequests.PrepareIssue(request, _optionsMonitor.CurrentValue, _guidGenerator);
        var stored = await _store.CreateAsync(create, cancellationToken).ConfigureAwait(false);
        var refreshToken = SessionRequests.CreateRefreshToken(keyRing, stored);

        var accessToken = await _accessTokenIssuer
            .IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = stored.Session,
                    Subject = request.Subject,
                    IsRefresh = false,
                    Realm = stored.Session.Realm,
                    AccessTokenLifetime = request.AccessTokenLifetime,
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await SessionRequests
            .NotifyLifecycleHooksAsync(
                _lifecycleHooks,
                _logger,
                nameof(ISessionLifecycleHook.OnIssuedAsync),
                stored.Session.SessionId,
                hook => hook.OnIssuedAsync(stored.Session, cancellationToken)
            )
            .ConfigureAwait(false);

        return new SessionIssued
        {
            Session = stored.Session,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
        };
    }

    public async Task<SessionRefreshResult> RefreshAsync(
        SessionRefreshRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        var requestedRealm = SessionRequests.NormalizeRealm(request.Realm, nameof(request.Realm));

        if (request.AccessTokenLifetime is { } accessTokenLifetime)
        {
            Argument.IsPositive(accessTokenLifetime, paramName: nameof(request.AccessTokenLifetime));
        }

        if (!RefreshTokenProtector.TryParse(request.RefreshToken, out var parsed))
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.InvalidToken);
        }

        var existing = await _store.GetAsync(parsed.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.NotFound);
        }

        var options = _optionsMonitor.CurrentValue;
        var keyRing = SessionRequests.CreateKeyRing(options);

        if (SessionRequests.CheckRefresh(requestedRealm, keyRing, existing, in parsed) is { } refusal)
        {
            // An unverified caller learns nothing about the session it named.
            return SessionRefreshResult.Failure(
                refusal,
                session: refusal == SessionRefreshFailureReason.RefreshNotAllowed ? existing.Session : null
            );
        }

        var rotate = SessionRequests.PrepareRotate(request, options, existing.Session, parsed.Generation);

        // A replayed token revokes the chain whatever the validators would say, so it is recognized before they run: a
        // validator that refuses the account would otherwise hide a stolen token. Generations only grow, so an older one
        // can never rotate here, and with the Conflict policy the store reissues nothing either.
        if (_refreshValidators.Count > 0 && parsed.Generation < existing.Session.Generation)
        {
            var replayed = await _store
                .RotateAsync(rotate with { GracePolicy = SessionGracePolicy.Conflict }, cancellationToken)
                .ConfigureAwait(false);

            if (replayed.FailureReason != SessionRefreshFailureReason.ConcurrentRefreshConflict)
            {
                return await _FailRefreshAsync(replayed, existing.Session, cancellationToken).ConfigureAwait(false);
            }
        }

        // Run domain eligibility validators AFTER HMAC verification and BEFORE committing generation increment,
        // so locked/suspended/stamp-mismatched accounts never advance generation or burn the token.
        if (_refreshValidators.Count > 0 && !existing.Session.IsRevoked)
        {
            var validationContext = new SessionRefreshValidationContext
            {
                Session = existing.Session,
                Request = request,
            };

            foreach (var validator in _refreshValidators)
            {
                var decision = await validator
                    .ValidateAsync(validationContext, cancellationToken)
                    .ConfigureAwait(false);

                if (!decision.Allowed)
                {
                    if (decision.RevokeSession)
                    {
                        await RevokeAsync(
                                existing.Session.SessionId,
                                decision.RevocationReason,
                                decision.Detail,
                                revokedBySubjectId: null,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    return SessionRefreshResult.Failure(
                        SessionRefreshFailureReason.ValidationRejected,
                        session: existing.Session,
                        rejectionDetail: decision.Detail
                    );
                }
            }
        }

        var rotated = await _store.RotateAsync(rotate, cancellationToken).ConfigureAwait(false);

        if (!rotated.Succeeded || rotated.Record is null)
        {
            return await _FailRefreshAsync(rotated, existing.Session, cancellationToken).ConfigureAwait(false);
        }

        var refreshToken = SessionRequests.CreateRefreshToken(keyRing, rotated.Record);

        var accessToken = await _accessTokenIssuer
            .IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = rotated.Record.Session,
                    Subject = null,
                    IsRefresh = true,
                    Realm = rotated.Record.Session.Realm,
                    AccessTokenLifetime = request.AccessTokenLifetime,
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await SessionRequests
            .NotifyLifecycleHooksAsync(
                _lifecycleHooks,
                _logger,
                nameof(ISessionLifecycleHook.OnRotatedAsync),
                rotated.Record.Session.SessionId,
                hook => hook.OnRotatedAsync(rotated.Record.Session, rotated.ReusedWithinGrace, cancellationToken)
            )
            .ConfigureAwait(false);

        return SessionRefreshResult.Success(
            rotated.Record.Session,
            accessToken,
            refreshToken,
            rotated.ReusedWithinGrace
        );
    }

    private async Task<SessionRefreshResult> _FailRefreshAsync(
        SessionStoreRotateResult rotated,
        SessionRecord existing,
        CancellationToken cancellationToken
    )
    {
        var session = rotated.Record?.Session ?? existing;

        if (rotated.FailureReason == SessionRefreshFailureReason.TokenReuseDetected)
        {
            _logger.LogRefreshTokenReuseDetected(session.SessionId);

            await SessionRequests
                .NotifyLifecycleHooksAsync(
                    _lifecycleHooks,
                    _logger,
                    nameof(ISessionLifecycleHook.OnReuseDetectedAsync),
                    session.SessionId,
                    hook => hook.OnReuseDetectedAsync(session, cancellationToken)
                )
                .ConfigureAwait(false);
        }

        return SessionRefreshResult.Failure(
            rotated.FailureReason ?? SessionRefreshFailureReason.InvalidToken,
            session: session
        );
    }

    public async Task<SessionStepUpResult?> StepUpAsync(
        SessionStepUpRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.SessionId);
        Argument.IsNotNullOrEmpty(request.Proofs);

        if (request.MintAccessToken && request.AccessTokenLifetime is { } accessTokenLifetime)
        {
            Argument.IsPositive(accessTokenLifetime, paramName: nameof(request.AccessTokenLifetime));
        }

        var requestedRealm = SessionRequests.NormalizeRealm(request.Realm, nameof(request.Realm));
        var existing = await _store.GetAsync(request.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null || !string.Equals(existing.Session.Realm, requestedRealm, StringComparison.Ordinal))
        {
            return null;
        }

        var updated = await _store
            .RecordFactorProofsAsync(request.SessionId, request.Proofs, cancellationToken)
            .ConfigureAwait(false);

        if (updated is null)
        {
            return null;
        }

        AccessTokenIssued? accessToken = null;

        if (request.MintAccessToken)
        {
            accessToken = await _accessTokenIssuer
                .IssueAsync(
                    new AccessTokenIssueRequest
                    {
                        Session = updated,
                        Subject = null,
                        IsRefresh = false,
                        Realm = updated.Realm,
                        AccessTokenLifetime = request.AccessTokenLifetime,
                        AdditionalClaims = request.AdditionalClaims,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new SessionStepUpResult { Session = updated, AccessToken = accessToken };
    }

    public Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(sessionId);
        Argument.IsNotNull(proofs);

        return _store.ReplaceFactorProofsAsync(sessionId, proofs, cancellationToken);
    }

    public async Task<SessionScopeUpdateResult?> UpdateScopeAsync(
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var (update, requestedRealm) = SessionRequests.PrepareScopeUpdate(request);

        if (request.MintAccessToken && request.AccessTokenLifetime is { } accessTokenLifetime)
        {
            Argument.IsPositive(accessTokenLifetime, paramName: nameof(request.AccessTokenLifetime));
        }

        var existing = await _store.GetAsync(request.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null || !string.Equals(existing.Session.Realm, requestedRealm, StringComparison.Ordinal))
        {
            return null;
        }

        var updated = await _store.UpdateScopeAsync(update, cancellationToken).ConfigureAwait(false);

        if (updated is null)
        {
            return null;
        }

        AccessTokenIssued? accessToken = null;

        if (request.MintAccessToken)
        {
            accessToken = await _accessTokenIssuer
                .IssueAsync(
                    new AccessTokenIssueRequest
                    {
                        Session = updated,
                        Subject = null,
                        IsRefresh = false,
                        Realm = updated.Realm,
                        AccessTokenLifetime = request.AccessTokenLifetime,
                        AdditionalClaims = request.AdditionalClaims,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new SessionScopeUpdateResult { Session = updated, AccessToken = accessToken };
    }

    public async Task<SessionRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(sessionId);

        var record = await _store.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return record?.Session;
    }

    public Task<SessionRecord?> GetActiveAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(sessionId);

        return _store.GetActiveAsync(sessionId, cancellationToken);
    }

    public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(sessionId);

        return _store.IsActiveAsync(sessionId, cancellationToken);
    }

    public Task<IReadOnlySet<Guid>> GetActiveIdsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sessionIds);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlySet<Guid>>(cancellationToken);
        }

        if (sessionIds.Count == 0)
        {
            return Task.FromResult<IReadOnlySet<Guid>>(FrozenSet<Guid>.Empty);
        }

        return _store.GetActiveIdsAsync(sessionIds, cancellationToken);
    }

    public async Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        SessionRequests.ValidateRevoke(sessionId, revocationDetail, revokedBySubjectId);

        var revoked = await _store
            .RevokeAsync(sessionId, reason, revocationDetail, revokedBySubjectId, cancellationToken)
            .ConfigureAwait(false);

        if (revoked)
        {
            await SessionRequests
                .NotifyLifecycleHooksAsync(
                    _lifecycleHooks,
                    _logger,
                    nameof(ISessionLifecycleHook.OnRevokedAsync),
                    sessionId,
                    hook => hook.OnRevokedAsync(sessionId, reason, revocationDetail, cancellationToken)
                )
                .ConfigureAwait(false);
        }

        return revoked;
    }

    public async Task<SessionRecord?> RevokeByRefreshTokenAsync(
        string refreshToken,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        SessionRequests.ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!RefreshTokenProtector.TryParse(refreshToken, out var parsed))
        {
            return null;
        }

        var existing = await _store.GetAsync(parsed.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return null;
        }

        var keyRing = SessionRequests.CreateKeyRing(_optionsMonitor.CurrentValue);

        if (!SessionRequests.VerifyRefreshTokenForRevocation(keyRing, existing, in parsed))
        {
            return null;
        }

        var revoked = await _store
            .RevokeActiveAsync(parsed.SessionId, reason, revocationDetail, revokedBySubjectId, cancellationToken)
            .ConfigureAwait(false);

        if (revoked is not null)
        {
            await SessionRequests
                .NotifyLifecycleHooksAsync(
                    _lifecycleHooks,
                    _logger,
                    nameof(ISessionLifecycleHook.OnRevokedAsync),
                    revoked.SessionId,
                    hook => hook.OnRevokedAsync(revoked.SessionId, reason, revocationDetail, cancellationToken)
                )
                .ConfigureAwait(false);
        }

        return revoked;
    }

    public async Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        SessionRevocationReason reason = SessionRevocationReason.AdminRevoked,
        Guid? exceptSessionId = null,
        string? accountId = null,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        SessionRequests.ValidateRevokeAll(subjectId, tenantId, accountId, revocationDetail, revokedBySubjectId);

        var revoked = await _store
            .RevokeAllForSubjectAsync(
                subjectId,
                tenantId,
                accountId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                exceptSessionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_lifecycleHooks.Count > 0)
        {
            foreach (var session in revoked)
            {
                var effectiveReason = session.RevocationReason ?? reason;
                await SessionRequests
                    .NotifyLifecycleHooksAsync(
                        _lifecycleHooks,
                        _logger,
                        nameof(ISessionLifecycleHook.OnRevokedAsync),
                        session.SessionId,
                        hook =>
                            hook.OnRevokedAsync(
                                session.SessionId,
                                effectiveReason,
                                session.RevocationDetail,
                                cancellationToken
                            )
                    )
                    .ConfigureAwait(false);
            }
        }

        return revoked;
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        string? accountId = null,
        CancellationToken cancellationToken = default
    )
    {
        PortableField.Required(subjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(subjectId));
        PortableField.Optional(tenantId, SessionFieldLimits.TenantIdMaxLength, nameof(tenantId));
        PortableField.Optional(accountId, SessionFieldLimits.AccountIdMaxLength, nameof(accountId));

        return _store.ListActiveForSubjectAsync(subjectId, tenantId, accountId, cancellationToken);
    }

    public Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);
        PortableField.Required(query.SubjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(query.SubjectId));
        PortableField.Optional(query.TenantId, SessionFieldLimits.TenantIdMaxLength, nameof(query.TenantId));
        PortableField.Optional(query.AccountId, SessionFieldLimits.AccountIdMaxLength, nameof(query.AccountId));
        Argument.IsPositiveOrZero(query.Offset, paramName: nameof(query.Offset));
        Argument.IsPositive(query.Limit, paramName: nameof(query.Limit));
        Argument.IsLessThanOrEqualTo(query.Limit, 500, paramName: nameof(query.Limit));

        return _store.ListForSubjectAsync(query, cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(batchSize);

        return _store.PurgeExpiredAsync(
            SqlPortable.Truncate(_optionsMonitor.CurrentValue.RevokedRetention),
            batchSize,
            cancellationToken
        );
    }
}
