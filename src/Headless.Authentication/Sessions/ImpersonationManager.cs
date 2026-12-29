// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Authentication.Internal;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class ImpersonationManager(
    ISessionStore store,
    IAccessTokenIssuer accessTokenIssuer,
    IGuidGenerator guidGenerator,
    IOptionsMonitor<SessionOptions> optionsMonitor,
    ILogger<ImpersonationManager> logger
) : IImpersonationManager
{
    private readonly ISessionStore _store = Argument.IsNotNull(store);
    private readonly IAccessTokenIssuer _accessTokenIssuer = Argument.IsNotNull(accessTokenIssuer);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly IOptionsMonitor<SessionOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly ILogger<ImpersonationManager> _logger = Argument.IsNotNull(logger);

    private static SecretKeyRing _CreateKeyRing(SessionOptions options) =>
        new(options.ActiveKeyId, options.Pepper, options.PreviousPeppers);

    public async Task<ImpersonationStartResult> StartAsync(
        ImpersonationStartRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.ImpersonatorSessionId);
        Argument.IsNotNull(request.TargetSubject);
        PortableField.Required(
            request.TargetSubject.SubjectId,
            SessionFieldLimits.SubjectIdMaxLength,
            nameof(request.TargetSubject.SubjectId)
        );
        PortableField.Optional(
            request.TargetSubject.TenantId,
            SessionFieldLimits.TenantIdMaxLength,
            nameof(request.TargetSubject.TenantId)
        );
        PortableField.Optional(
            request.TargetSubject.AccountId,
            SessionFieldLimits.AccountIdMaxLength,
            nameof(request.TargetSubject.AccountId)
        );
        PortableField.Optional(
            request.TargetSubject.AccountType,
            SessionFieldLimits.AccountTypeMaxLength,
            nameof(request.TargetSubject.AccountType)
        );
        Argument.IsNotNullOrWhiteSpace(request.Reason);
        Argument.IsLessThanOrEqualTo(request.Reason.Length, SessionFieldLimits.ImpersonationReasonMaxLength);
        var targetRealm = SessionRequests.NormalizeRealm(request.TargetRealm, nameof(request.TargetRealm));

        if (request.Duration is { } requestedDuration)
        {
            _ = SessionRequests.RequirePositiveDuration(
                requestedDuration,
                nameof(request.Duration),
                "Impersonation Duration"
            );
        }

        if (request.AccessTokenLifetime is { } accessTokenLifetime)
        {
            Argument.IsPositive(accessTokenLifetime, paramName: nameof(request.AccessTokenLifetime));
        }

        // Single query verifies the administrator session AND its entire ancestor chain are active.
        var parent = await _store
            .GetActiveAsync(request.ImpersonatorSessionId, cancellationToken)
            .ConfigureAwait(false);

        if (parent is null)
        {
            return ImpersonationStartResult.Failure(ImpersonationStartFailureReason.ImpersonatorSessionInactive);
        }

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
            return ImpersonationStartResult.Failure(ImpersonationStartFailureReason.MaxActorChainDepthExceeded);
        }

        var options = _optionsMonitor.CurrentValue;
        var keyRing = _CreateKeyRing(options);

        var duration = request.Duration ?? options.DefaultImpersonationLifetime;

        if (duration > options.MaxImpersonationLifetime)
        {
            duration = options.MaxImpersonationLifetime;
        }

        duration = SessionRequests.RequirePositiveDuration(
            duration,
            nameof(request.Duration),
            "Impersonation Duration"
        );

        var impersonation = new SessionImpersonation
        {
            ImpersonatorSessionId = parent.SessionId,
            ImpersonatorSubjectId = parent.SubjectId,
            Reason = request.Reason,
            ActorChain = actorChain,
        };

        // Do NOT inherit administrator FactorProofs by default so impersonation tokens cannot satisfy step-up gates
        // meant for the target user unless explicitly requested.
        IReadOnlyList<AuthenticationMethodProof> factorProofs = request.CopyImpersonatorFactorProofs
            ? parent.FactorProofs
            : [];

        var sessionId = _guidGenerator.Create();
        var sessionSalt = RandomNumberGenerator.GetBytes(32);

        SessionStoreRecord stored;

        try
        {
            stored = await _store
                .CreateAsync(
                    new SessionStoreCreateRequest
                    {
                        SessionId = sessionId,
                        TenantId = request.TargetSubject.TenantId,
                        Realm = targetRealm,
                        SubjectId = request.TargetSubject.SubjectId,
                        AccountId = request.TargetSubject.AccountId,
                        AccountType = request.TargetSubject.AccountType,
                        LifetimeClass = SessionLifetimeClass.ShortLived,
                        AllowRefresh = request.AllowRefresh,
                        SessionSalt = sessionSalt,
                        KeyId = keyRing.ActiveKeyId,
                        IdleLifetime = duration,
                        AbsoluteLifetime = duration,
                        AbsoluteExpiresAtCap = parent.AbsoluteExpiresAt,
                        FactorProofs = factorProofs,
                        Impersonation = impersonation,
                        DeviceMetadata = request.DeviceMetadata ?? parent.DeviceMetadata,
                        Metadata = request.Metadata,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException)
        {
            // Parent's AbsoluteExpiresAt elapsed between GetActiveAsync and CreateAsync on the store clock.
            return ImpersonationStartResult.Failure(ImpersonationStartFailureReason.ImpersonatorSessionInactive);
        }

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
                    Subject = request.TargetSubject,
                    IsRefresh = false,
                    Realm = stored.Session.Realm,
                    AccessTokenLifetime = request.AccessTokenLifetime,
                    AdditionalClaims = request.AdditionalClaims,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _logger.LogImpersonationStarted(stored.Session.SessionId, parent.SessionId);

        return ImpersonationStartResult.Success(
            new SessionIssued
            {
                Session = stored.Session,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
            }
        );
    }

    public async Task<bool> StopAsync(
        Guid impersonationSessionId,
        string? impersonatorSubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(impersonationSessionId);
        PortableField.Optional(
            impersonatorSubjectId,
            SessionFieldLimits.SubjectIdMaxLength,
            nameof(impersonatorSubjectId)
        );

        var existing = await _store.GetAsync(impersonationSessionId, cancellationToken).ConfigureAwait(false);

        if (existing?.Session.Impersonation is null)
        {
            return false;
        }

        if (
            impersonatorSubjectId is not null
            && !string.Equals(
                existing.Session.Impersonation.ImpersonatorSubjectId,
                impersonatorSubjectId,
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        var revoked = await _store
            .RevokeAsync(
                impersonationSessionId,
                SessionRevocationReason.ImpersonationEnded,
                revocationDetail: null,
                revokedBySubjectId: impersonatorSubjectId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (revoked)
        {
            _logger.LogImpersonationStopped(impersonationSessionId);
        }

        return revoked;
    }
}
