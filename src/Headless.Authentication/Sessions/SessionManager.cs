// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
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

    private static SecretKeyRing _CreateKeyRing(SessionOptions options) =>
        new(options.ActiveKeyId, options.Pepper, options.PreviousPeppers);

    public async Task<SessionIssued> IssueAsync(
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Subject);
        _ValidatePortableRequired(
            request.Subject.SubjectId,
            SessionFieldLimits.SubjectIdMaxLength,
            nameof(request.Subject.SubjectId)
        );
        _ValidatePortableOptional(
            request.Subject.TenantId,
            SessionFieldLimits.TenantIdMaxLength,
            nameof(request.Subject.TenantId)
        );
        _ValidatePortableOptional(
            request.Subject.AccountId,
            SessionFieldLimits.AccountIdMaxLength,
            nameof(request.Subject.AccountId)
        );
        _ValidatePortableOptional(
            request.Subject.AccountType,
            SessionFieldLimits.AccountTypeMaxLength,
            nameof(request.Subject.AccountType)
        );

        var realm = _NormalizeRealm(request.Realm, nameof(request.Realm));

        var options = _optionsMonitor.CurrentValue;
        var keyRing = _CreateKeyRing(options);

        var (idle, absolute) = options.ResolveLifetimes(
            request.LifetimeClass,
            request.Subject.AccountType,
            request.CustomIdleLifetime,
            request.CustomAbsoluteLifetime
        );

        idle = SqlPortable.Truncate(idle);
        absolute = SqlPortable.Truncate(absolute);

        var sessionId = _guidGenerator.Create();
        var sessionSalt = RandomNumberGenerator.GetBytes(32);

        var stored = await _store
            .CreateAsync(
                new SessionStoreCreateRequest
                {
                    SessionId = sessionId,
                    TenantId = request.Subject.TenantId,
                    Realm = realm,
                    SubjectId = request.Subject.SubjectId,
                    AccountId = request.Subject.AccountId,
                    AccountType = request.Subject.AccountType,
                    LifetimeClass = request.LifetimeClass,
                    AllowRefresh = true,
                    SessionSalt = sessionSalt,
                    KeyId = keyRing.ActiveKeyId,
                    IdleLifetime = idle,
                    AbsoluteLifetime = absolute,
                    AbsoluteExpiresAtCap = request.CustomAbsoluteExpiresAt,
                    FactorProofs = request.Subject.Proofs,
                    DeviceMetadata = request.DeviceMetadata,
                    Metadata = request.Metadata,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var refreshToken = RefreshTokenProtector.Protect(
            keyRing,
            stored.SessionSalt.Span,
            stored.Session.SessionId,
            stored.Session.Generation,
            stored.KeyId
        );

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

        foreach (var hook in _lifecycleHooks)
        {
            await hook.OnIssuedAsync(stored.Session, cancellationToken).ConfigureAwait(false);
        }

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
        var keyRing = _CreateKeyRing(options);

        if (!RefreshTokenProtector.Verify(keyRing, existing.SessionSalt.Span, in parsed))
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.InvalidToken);
        }

        // Enforce strict trust-domain isolation: a refresh token issued in one realm can never mint tokens or run
        // validators/rotation in another realm.
        var requestedRealm = _NormalizeRealm(request.Realm, nameof(request.Realm));

        if (!string.Equals(existing.Session.Realm, requestedRealm, StringComparison.Ordinal))
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.InvalidToken);
        }

        if (!existing.Session.AllowRefresh)
        {
            return SessionRefreshResult.Failure(
                SessionRefreshFailureReason.RefreshNotAllowed,
                session: existing.Session
            );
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

        // Preserve the lifetime class and account type chosen at sign-in across every rotation.
        var (idle, _) = options.ResolveLifetimes(
            existing.Session.LifetimeClass,
            existing.Session.AccountType,
            customIdle: request.CustomIdleLifetime,
            customAbsolute: null
        );
        idle = SqlPortable.Truncate(idle);

        var graceWindow = SqlPortable.Truncate(request.CustomGraceWindow ?? options.GraceWindow);

        var rotated = await _store
            .RotateAsync(
                new SessionStoreRotateRequest
                {
                    SessionId = parsed.SessionId,
                    PresentedGeneration = parsed.Generation,
                    IdleLifetime = idle,
                    GraceWindow = graceWindow,
                    GracePolicy = options.GracePolicy,
                    DeviceMetadata = request.DeviceMetadata,
                    MetadataUpdates = request.MetadataUpdates,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!rotated.Succeeded || rotated.Record is null)
        {
            var failureSession = rotated.Record?.Session ?? existing.Session;

            if (rotated.FailureReason == SessionRefreshFailureReason.TokenReuseDetected)
            {
                _logger.LogRefreshTokenReuseDetected(parsed.SessionId);

                foreach (var hook in _lifecycleHooks)
                {
                    await hook.OnReuseDetectedAsync(failureSession, cancellationToken).ConfigureAwait(false);
                }
            }

            return SessionRefreshResult.Failure(
                rotated.FailureReason ?? SessionRefreshFailureReason.InvalidToken,
                session: failureSession
            );
        }

        var refreshToken = RefreshTokenProtector.Protect(
            keyRing,
            rotated.Record.SessionSalt.Span,
            rotated.Record.Session.SessionId,
            rotated.Record.Session.Generation,
            rotated.Record.KeyId
        );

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

        foreach (var hook in _lifecycleHooks)
        {
            await hook.OnRotatedAsync(rotated.Record.Session, rotated.ReusedWithinGrace, cancellationToken)
                .ConfigureAwait(false);
        }

        return SessionRefreshResult.Success(
            rotated.Record.Session,
            accessToken,
            refreshToken,
            rotated.ReusedWithinGrace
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

        var requestedRealm = _NormalizeRealm(request.Realm, nameof(request.Realm));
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
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.SessionId);

        if (request.UpdateTenantId)
        {
            _ValidatePortableOptional(request.TenantId, SessionFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        }

        if (request.UpdateAccountId)
        {
            _ValidatePortableOptional(
                request.AccountId,
                SessionFieldLimits.AccountIdMaxLength,
                nameof(request.AccountId)
            );
        }

        if (request.UpdateAccountType)
        {
            _ValidatePortableOptional(
                request.AccountType,
                SessionFieldLimits.AccountTypeMaxLength,
                nameof(request.AccountType)
            );
        }

        var requestedRealm = _NormalizeRealm(request.Realm, nameof(request.Realm));
        var existing = await _store.GetAsync(request.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null || !string.Equals(existing.Session.Realm, requestedRealm, StringComparison.Ordinal))
        {
            return null;
        }

        var updated = await _store
            .UpdateScopeAsync(
                new SessionStoreScopeUpdate
                {
                    SessionId = request.SessionId,
                    UpdateTenantId = request.UpdateTenantId,
                    TenantId = request.TenantId,
                    UpdateAccountId = request.UpdateAccountId,
                    AccountId = request.AccountId,
                    UpdateAccountType = request.UpdateAccountType,
                    AccountType = request.AccountType,
                    MetadataUpdates = request.MetadataUpdates,
                    MetadataKeysToRemove = request.MetadataKeysToRemove,
                },
                cancellationToken
            )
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

    public async Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(sessionId);
        _ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);

        var revoked = await _store
            .RevokeAsync(sessionId, reason, revocationDetail, revokedBySubjectId, cancellationToken)
            .ConfigureAwait(false);

        if (revoked)
        {
            foreach (var hook in _lifecycleHooks)
            {
                await hook.OnRevokedAsync(sessionId, reason, revocationDetail, cancellationToken).ConfigureAwait(false);
            }
        }

        return revoked;
    }

    public Task<int> RevokeAllForSubjectAsync(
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
        _ValidatePortableRequired(subjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(subjectId));
        _ValidatePortableOptional(tenantId, SessionFieldLimits.TenantIdMaxLength, nameof(tenantId));
        _ValidatePortableOptional(accountId, SessionFieldLimits.AccountIdMaxLength, nameof(accountId));
        _ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);

        return _store.RevokeAllForSubjectAsync(
            subjectId,
            tenantId,
            accountId,
            reason,
            revocationDetail,
            revokedBySubjectId,
            exceptSessionId,
            cancellationToken
        );
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        string? accountId = null,
        CancellationToken cancellationToken = default
    )
    {
        _ValidatePortableRequired(subjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(subjectId));
        _ValidatePortableOptional(tenantId, SessionFieldLimits.TenantIdMaxLength, nameof(tenantId));
        _ValidatePortableOptional(accountId, SessionFieldLimits.AccountIdMaxLength, nameof(accountId));

        return _store.ListActiveForSubjectAsync(subjectId, tenantId, accountId, cancellationToken);
    }

    public Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);
        _ValidatePortableRequired(query.SubjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(query.SubjectId));
        _ValidatePortableOptional(query.TenantId, SessionFieldLimits.TenantIdMaxLength, nameof(query.TenantId));
        _ValidatePortableOptional(query.AccountId, SessionFieldLimits.AccountIdMaxLength, nameof(query.AccountId));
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

    private static void _ValidateRevocationMetadata(string? revocationDetail, string? revokedBySubjectId)
    {
        if (revocationDetail is not null)
        {
            Argument.IsLessThanOrEqualTo(
                revocationDetail.Length,
                SessionFieldLimits.RevocationDetailMaxLength,
                paramName: nameof(revocationDetail)
            );
        }

        _ValidatePortableOptional(
            revokedBySubjectId,
            SessionFieldLimits.SubjectIdMaxLength,
            nameof(revokedBySubjectId)
        );
    }

    private static void _ValidatePortableRequired(string value, int maxLength, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName: paramName);
        Argument.IsPortableKey(value, paramName: paramName);
        Argument.IsLessThanOrEqualTo(value.Length, maxLength, paramName: paramName);
    }

    private static string? _NormalizeRealm(string? realm, string paramName)
    {
        if (string.IsNullOrWhiteSpace(realm))
        {
            return null;
        }

        Argument.IsPortableKey(realm, paramName: paramName);
        Argument.IsLessThanOrEqualTo(realm.Length, SessionFieldLimits.RealmMaxLength, paramName: paramName);
        return realm;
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
