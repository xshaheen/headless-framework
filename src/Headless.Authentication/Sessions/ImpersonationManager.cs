// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class ImpersonationManager(
    ISessionStore store,
    IAccessTokenIssuer accessTokenIssuer,
    IGuidGenerator guidGenerator,
    IOptions<SessionOptions> optionsAccessor,
    ILogger<ImpersonationManager> logger
) : IImpersonationManager
{
    private readonly ISessionStore _store = Argument.IsNotNull(store);
    private readonly IAccessTokenIssuer _accessTokenIssuer = Argument.IsNotNull(accessTokenIssuer);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly SessionOptions _options = Argument.IsNotNull(optionsAccessor).Value;
    private readonly ILogger<ImpersonationManager> _logger = Argument.IsNotNull(logger);
    private readonly SecretKeyRing _keyRing = new(
        optionsAccessor.Value.ActiveKeyId,
        optionsAccessor.Value.Pepper,
        optionsAccessor.Value.PreviousPeppers
    );

    public async Task<SessionIssued> StartAsync(
        ImpersonationStartRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.ImpersonatorSessionId);
        Argument.IsNotNull(request.TargetSubject);
        Argument.IsNotNullOrWhiteSpace(request.TargetSubject.SubjectId);
        Argument.IsPortableKey(request.TargetSubject.SubjectId);
        Argument.IsNotNullOrWhiteSpace(request.Reason);
        Argument.IsLessThanOrEqualTo(request.Reason.Length, SessionFieldLimits.ImpersonationReasonMaxLength);

        var parentActive = await _store
            .IsActiveAsync(request.ImpersonatorSessionId, cancellationToken)
            .ConfigureAwait(false);

        if (!parentActive)
        {
            throw new InvalidOperationException(
                "Cannot start impersonation because the impersonator session is not active."
            );
        }

        var parentRecord = await _store.GetAsync(request.ImpersonatorSessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Cannot start impersonation because the impersonator session was not found."
            );

        var parent = parentRecord.Session;

        // Bind to the administrator's session chain id (not any single generation), preserving any nested actor chain.
        var actorChain = new ActorClaim
        {
            SubjectId = parent.SubjectId,
            SessionId = parent.SessionId,
            TenantId = parent.TenantId,
            Actor = parent.Impersonation?.ActorChain,
        };

        if (actorChain.Depth > SessionFieldLimits.MaxActorChainDepth)
        {
            throw new InvalidOperationException(
                $"Impersonation actor chain depth cannot exceed {SessionFieldLimits.MaxActorChainDepth}."
            );
        }

        var duration = request.Duration ?? _options.DefaultImpersonationLifetime;
        Argument.IsPositive(duration, paramName: nameof(request.Duration));

        if (duration > _options.MaxImpersonationLifetime)
        {
            duration = _options.MaxImpersonationLifetime;
        }

        duration = SqlPortable.Truncate(duration);

        var impersonation = new SessionImpersonation
        {
            ImpersonatorSessionId = parent.SessionId,
            ImpersonatorSubjectId = parent.SubjectId,
            Reason = request.Reason,
            ActorChain = actorChain,
        };

        var sessionId = _guidGenerator.Create();
        var sessionSalt = RandomNumberGenerator.GetBytes(32);

        var stored = await _store
            .CreateAsync(
                new SessionStoreCreateRequest
                {
                    SessionId = sessionId,
                    TenantId = request.TargetSubject.TenantId,
                    SubjectId = request.TargetSubject.SubjectId,
                    AccountType = request.TargetSubject.AccountType,
                    LifetimeClass = SessionLifetimeClass.ShortLived,
                    SessionSalt = sessionSalt,
                    KeyId = _keyRing.ActiveKeyId,
                    IdleLifetime = duration,
                    AbsoluteLifetime = duration,
                    FactorProofs = parent.FactorProofs,
                    Impersonation = impersonation,
                    DeviceMetadata = request.DeviceMetadata ?? parent.DeviceMetadata,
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
                    Subject = request.TargetSubject,
                    IsRefresh = false,
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _logger.LogImpersonationStarted(stored.Session.SessionId, parent.SessionId);

        return new SessionIssued
        {
            Session = stored.Session,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
        };
    }

    public async Task<bool> StopAsync(Guid impersonationSessionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(impersonationSessionId);

        var revoked = await _store
            .RevokeAsync(impersonationSessionId, SessionRevocationReason.ImpersonationEnded, cancellationToken)
            .ConfigureAwait(false);

        if (revoked)
        {
            _logger.LogImpersonationStopped(impersonationSessionId);
        }

        return revoked;
    }
}
