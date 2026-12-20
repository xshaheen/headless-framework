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
    IOptions<SessionOptions> optionsAccessor,
    ILogger<SessionManager> logger
) : ISessionManager
{
    private readonly ISessionStore _store = Argument.IsNotNull(store);
    private readonly IAccessTokenIssuer _accessTokenIssuer = Argument.IsNotNull(accessTokenIssuer);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly SessionOptions _options = Argument.IsNotNull(optionsAccessor).Value;
    private readonly ILogger<SessionManager> _logger = Argument.IsNotNull(logger);
    private readonly SecretKeyRing _keyRing = new(
        optionsAccessor.Value.ActiveKeyId,
        optionsAccessor.Value.Pepper,
        optionsAccessor.Value.PreviousPeppers
    );

    public async Task<SessionIssued> IssueAsync(
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Subject);
        Argument.IsNotNullOrWhiteSpace(request.Subject.SubjectId);
        Argument.IsPortableKey(request.Subject.SubjectId);
        Argument.IsLessThanOrEqualTo(request.Subject.SubjectId.Length, SessionFieldLimits.SubjectIdMaxLength);

        if (request.Subject.TenantId is not null)
        {
            Argument.IsNotNullOrWhiteSpace(request.Subject.TenantId);
            Argument.IsPortableKey(request.Subject.TenantId);
            Argument.IsLessThanOrEqualTo(request.Subject.TenantId.Length, SessionFieldLimits.TenantIdMaxLength);
        }

        if (request.Subject.AccountType is not null)
        {
            Argument.IsNotNullOrWhiteSpace(request.Subject.AccountType);
            Argument.IsPortableKey(request.Subject.AccountType);
            Argument.IsLessThanOrEqualTo(request.Subject.AccountType.Length, SessionFieldLimits.AccountTypeMaxLength);
        }

        var (idle, absolute) = _options.ResolveLifetimes(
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
                    SubjectId = request.Subject.SubjectId,
                    AccountType = request.Subject.AccountType,
                    LifetimeClass = request.LifetimeClass,
                    SessionSalt = sessionSalt,
                    KeyId = _keyRing.ActiveKeyId,
                    IdleLifetime = idle,
                    AbsoluteLifetime = absolute,
                    FactorProofs = request.Subject.Proofs,
                    DeviceMetadata = request.DeviceMetadata,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var refreshToken = RefreshTokenProtector.Protect(
            _keyRing,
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
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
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

        if (!RefreshTokenProtector.TryParse(request.RefreshToken, out var parsed))
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.InvalidToken);
        }

        var existing = await _store.GetAsync(parsed.SessionId, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.NotFound);
        }

        if (!RefreshTokenProtector.Verify(_keyRing, existing.SessionSalt.Span, in parsed))
        {
            return SessionRefreshResult.Failure(SessionRefreshFailureReason.InvalidToken);
        }

        // Preserve the lifetime class and account type chosen at sign-in across every rotation.
        var (idle, _) = _options.ResolveLifetimes(
            existing.Session.LifetimeClass,
            existing.Session.AccountType,
            customIdle: null,
            customAbsolute: null
        );
        idle = SqlPortable.Truncate(idle);

        var graceWindow = SqlPortable.Truncate(_options.GraceWindow);

        var rotated = await _store
            .RotateAsync(
                new SessionStoreRotateRequest
                {
                    SessionId = parsed.SessionId,
                    PresentedGeneration = parsed.Generation,
                    IdleLifetime = idle,
                    GraceWindow = graceWindow,
                    GracePolicy = _options.GracePolicy,
                    DeviceMetadata = request.DeviceMetadata,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!rotated.Succeeded || rotated.Record is null)
        {
            if (rotated.FailureReason == SessionRefreshFailureReason.TokenReuseDetected)
            {
                _logger.LogRefreshTokenReuseDetected(parsed.SessionId);
            }

            return SessionRefreshResult.Failure(rotated.FailureReason ?? SessionRefreshFailureReason.InvalidToken);
        }

        var refreshToken = RefreshTokenProtector.Protect(
            _keyRing,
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
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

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

        var updated = await _store
            .RecordFactorProofsAsync(request.SessionId, request.Proofs, cancellationToken)
            .ConfigureAwait(false);

        if (updated is null)
        {
            return null;
        }

        var accessToken = await _accessTokenIssuer
            .IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = updated,
                    Subject = null,
                    IsRefresh = false,
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new SessionStepUpResult { Session = updated, AccessToken = accessToken };
    }

    public async Task<SessionRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(sessionId);

        var record = await _store.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return record?.Session;
    }

    public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(sessionId);

        return _store.IsActiveAsync(sessionId, cancellationToken);
    }

    public Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(sessionId);

        return _store.RevokeAsync(sessionId, reason, cancellationToken);
    }

    public Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        SessionRevocationReason reason = SessionRevocationReason.AdminRevoked,
        Guid? exceptSessionId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsPortableKey(subjectId);

        if (tenantId is not null)
        {
            Argument.IsNotNullOrWhiteSpace(tenantId);
            Argument.IsPortableKey(tenantId);
        }

        return _store.RevokeAllForSubjectAsync(subjectId, tenantId, reason, exceptSessionId, cancellationToken);
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsPortableKey(subjectId);

        if (tenantId is not null)
        {
            Argument.IsNotNullOrWhiteSpace(tenantId);
            Argument.IsPortableKey(tenantId);
        }

        return _store.ListActiveForSubjectAsync(subjectId, tenantId, cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(batchSize);

        return _store.PurgeExpiredAsync(SqlPortable.Truncate(_options.RevokedRetention), batchSize, cancellationToken);
    }
}
