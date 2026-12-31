// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Logging;

namespace Headless.Authentication;

/// <summary>
/// What the autonomous and the enlisted session paths share: validation, lifetimes, and refresh-token derivation. Only
/// where the write runs differs between them.
/// </summary>
internal static class SessionRequests
{
    public static SecretKeyRing CreateKeyRing(SessionOptions options) =>
        new(options.ActiveKeyId, options.Pepper, options.PreviousPeppers);

    public static (SessionStoreCreateRequest Create, SecretKeyRing KeyRing) PrepareIssue(
        SessionIssueRequest request,
        SessionOptions options,
        IGuidGenerator guidGenerator
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Subject);
        PortableField.Required(
            request.Subject.SubjectId,
            SessionFieldLimits.SubjectIdMaxLength,
            nameof(request.Subject.SubjectId)
        );
        PortableField.Optional(
            request.Subject.TenantId,
            SessionFieldLimits.TenantIdMaxLength,
            nameof(request.Subject.TenantId)
        );
        PortableField.Optional(
            request.Subject.AccountId,
            SessionFieldLimits.AccountIdMaxLength,
            nameof(request.Subject.AccountId)
        );
        PortableField.Optional(
            request.Subject.AccountType,
            SessionFieldLimits.AccountTypeMaxLength,
            nameof(request.Subject.AccountType)
        );

        var realm = NormalizeRealm(request.Realm, nameof(request.Realm));

        // Built before anything is stored: unusable key options must not leave behind a session nobody holds a token for.
        var keyRing = CreateKeyRing(options);

        if (request.CustomIdleLifetime is { } customIdle)
        {
            _ = RequirePositiveDuration(customIdle, nameof(request.CustomIdleLifetime), "Session CustomIdleLifetime");
        }

        if (request.CustomAbsoluteLifetime is { } customAbsolute)
        {
            _ = RequirePositiveDuration(
                customAbsolute,
                nameof(request.CustomAbsoluteLifetime),
                "Session CustomAbsoluteLifetime"
            );
        }

        var (idle, absolute) = options.ResolveLifetimes(
            request.LifetimeClass,
            request.Subject.AccountType,
            request.CustomIdleLifetime,
            request.CustomAbsoluteLifetime
        );

        idle = RequirePositiveDuration(idle, nameof(request.CustomIdleLifetime), "Session idle lifetime");
        absolute = RequirePositiveDuration(
            absolute,
            nameof(request.CustomAbsoluteLifetime),
            "Session absolute lifetime"
        );

        var sessionId = guidGenerator.Create();
        var sessionSalt = RandomNumberGenerator.GetBytes(32);

        var create = new SessionStoreCreateRequest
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
        };

        return (create, keyRing);
    }

    public static string CreateRefreshToken(SecretKeyRing keyRing, SessionStoreRecord stored)
    {
        return RefreshTokenProtector.Protect(
            keyRing,
            stored.SessionSalt.Span,
            stored.Session.SessionId,
            stored.Session.Generation,
            stored.KeyId
        );
    }

    /// <summary>
    /// Returns why a parsed refresh token may not refresh <paramref name="stored" />, or <see langword="null" /> when its
    /// signature, realm, and session permit it.
    /// </summary>
    public static SessionRefreshFailureReason? CheckRefresh(
        string? requestedRealm,
        SecretKeyRing keyRing,
        SessionStoreRecord stored,
        in RefreshTokenProtector.ParsedRefreshToken parsed
    )
    {
        if (!RefreshTokenProtector.Verify(keyRing, stored.SessionSalt.Span, in parsed))
        {
            return SessionRefreshFailureReason.InvalidToken;
        }

        // Enforce strict trust-domain isolation: a refresh token issued in one realm can never mint tokens or run
        // validators/rotation in another realm.
        if (!string.Equals(stored.Session.Realm, requestedRealm, StringComparison.Ordinal))
        {
            return SessionRefreshFailureReason.InvalidToken;
        }

        return stored.Session.AllowRefresh ? null : SessionRefreshFailureReason.RefreshNotAllowed;
    }

    /// <summary>
    /// Verifies a parsed refresh token for revocation without rotating or enforcing generation equality (the HMAC over
    /// the per-session salt and server pepper already rejects forgeries, so stale or post-failover generations can
    /// still sign out cleanly without triggering reuse detection).
    /// </summary>
    public static bool VerifyRefreshTokenForRevocation(
        SecretKeyRing keyRing,
        SessionStoreRecord stored,
        in RefreshTokenProtector.ParsedRefreshToken parsed
    )
    {
        return RefreshTokenProtector.Verify(keyRing, stored.SessionSalt.Span, in parsed);
    }

    public static async ValueTask NotifyLifecycleHooksAsync(
        IEnumerable<ISessionLifecycleHook> hooks,
        ILogger logger,
        string eventName,
        Guid sessionId,
        Func<ISessionLifecycleHook, Task> notify
    )
    {
        foreach (var hook in hooks)
        {
            try
            {
                await notify(hook).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Post-commit observer faults must not discard committed tokens or skip remaining hooks.
                logger.LogSessionLifecycleHookFailed(hook.GetType().Name, eventName, sessionId, ex);
            }
        }
    }

    public static SessionStoreRotateRequest PrepareRotate(
        SessionRefreshRequest request,
        SessionOptions options,
        SessionRecord session,
        long presentedGeneration
    )
    {
        TimeSpan idle;

        if (request.CustomIdleLifetime is { } customIdle)
        {
            // Keep the caller's override unclamped by the static class AbsoluteLifetime default; the store clamps
            // IdleExpiresAt against the session's actual AbsoluteExpiresAt.
            idle = RequirePositiveDuration(
                customIdle,
                nameof(request.CustomIdleLifetime),
                "Session CustomIdleLifetime"
            );
        }
        else
        {
            // Preserve the lifetime class and account type chosen at sign-in across every rotation.
            (idle, _) = options.ResolveLifetimes(
                session.LifetimeClass,
                session.AccountType,
                customIdle: null,
                customAbsolute: null
            );

            idle = RequirePositiveDuration(idle, nameof(request.CustomIdleLifetime), "Session idle lifetime");
        }
        var graceWindow = _ValidateGraceWindow(
            request.CustomGraceWindow ?? options.GraceWindow,
            nameof(request.CustomGraceWindow)
        );

        return new SessionStoreRotateRequest
        {
            SessionId = session.SessionId,
            PresentedGeneration = presentedGeneration,
            IdleLifetime = idle,
            GraceWindow = graceWindow,
            GracePolicy = options.GracePolicy,
            ActiveKeyId = options.ActiveKeyId,
            // The validators, the guard, and the idle lifetime above all depend on the scope that was read.
            ExpectedScope = new SessionStoreExpectedScope
            {
                TenantId = session.TenantId,
                AccountId = session.AccountId,
                AccountType = session.AccountType,
            },
            DeviceMetadata = request.DeviceMetadata,
            // Copied, because an in-memory unit applies the update at commit and the caller may have changed its
            // collection by then.
            MetadataUpdates = request.MetadataUpdates is null
                ? null
                : new Dictionary<string, string>(request.MetadataUpdates, StringComparer.Ordinal),
        };
    }

    public static TimeSpan RequirePositiveDuration(TimeSpan duration, string paramName, string label)
    {
        Argument.IsPositive(duration, paramName: paramName);
        var truncated = SqlPortable.Truncate(duration);

        if (truncated <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, $"{label} must be at least 1 microsecond.");
        }

        return truncated;
    }

    private static TimeSpan _ValidateGraceWindow(TimeSpan graceWindow, string paramName)
    {
        var maxGraceWindow = TimeSpan.FromMinutes(5);

        if (graceWindow < TimeSpan.Zero || graceWindow > maxGraceWindow)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                graceWindow,
                "Session CustomGraceWindow must be between 0 and 5 minutes."
            );
        }

        var truncated = SqlPortable.Truncate(graceWindow);

        if (graceWindow > TimeSpan.Zero && truncated <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                graceWindow,
                "Session CustomGraceWindow must be zero or at least 1 microsecond."
            );
        }

        return truncated;
    }

    public static (SessionStoreScopeUpdate Update, string? Realm) PrepareScopeUpdate(SessionScopeUpdateRequest request)
    {
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.SessionId);

        if (request.UpdateTenantId)
        {
            PortableField.Optional(request.TenantId, SessionFieldLimits.TenantIdMaxLength, nameof(request.TenantId));
        }

        if (request.UpdateAccountId)
        {
            PortableField.Optional(request.AccountId, SessionFieldLimits.AccountIdMaxLength, nameof(request.AccountId));
        }

        if (request.UpdateAccountType)
        {
            PortableField.Optional(
                request.AccountType,
                SessionFieldLimits.AccountTypeMaxLength,
                nameof(request.AccountType)
            );
        }

        var update = new SessionStoreScopeUpdate
        {
            SessionId = request.SessionId,
            UpdateTenantId = request.UpdateTenantId,
            TenantId = request.TenantId,
            UpdateAccountId = request.UpdateAccountId,
            AccountId = request.AccountId,
            UpdateAccountType = request.UpdateAccountType,
            AccountType = request.AccountType,
            // Copied, because an in-memory unit applies the update at commit and the caller may have changed its
            // collections by then.
            MetadataUpdates = request.MetadataUpdates is null
                ? null
                : new Dictionary<string, string>(request.MetadataUpdates, StringComparer.Ordinal),
            MetadataKeysToRemove = request.MetadataKeysToRemove is null ? null : [.. request.MetadataKeysToRemove],
        };

        return (update, NormalizeRealm(request.Realm, nameof(request.Realm)));
    }

    public static void ValidateRevoke(Guid sessionId, string? revocationDetail, string? revokedBySubjectId)
    {
        Argument.IsNotEmpty(sessionId);
        ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);
    }

    public static void ValidateRevokeAll(
        string subjectId,
        string? tenantId,
        string? accountId,
        string? revocationDetail,
        string? revokedBySubjectId
    )
    {
        PortableField.Required(subjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(subjectId));
        PortableField.Optional(tenantId, SessionFieldLimits.TenantIdMaxLength, nameof(tenantId));
        PortableField.Optional(accountId, SessionFieldLimits.AccountIdMaxLength, nameof(accountId));
        ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);
    }

    public static string? NormalizeRealm(string? realm, string paramName)
    {
        if (string.IsNullOrWhiteSpace(realm))
        {
            return null;
        }

        Argument.IsPortableKey(realm, paramName: paramName);
        Argument.IsLessThanOrEqualTo(realm.Length, SessionFieldLimits.RealmMaxLength, paramName: paramName);
        return realm;
    }

    public static void ValidateRevocationMetadata(string? revocationDetail, string? revokedBySubjectId)
    {
        if (revocationDetail is not null)
        {
            Argument.IsLessThanOrEqualTo(
                revocationDetail.Length,
                SessionFieldLimits.RevocationDetailMaxLength,
                paramName: nameof(revocationDetail)
            );
        }

        PortableField.Optional(revokedBySubjectId, SessionFieldLimits.SubjectIdMaxLength, nameof(revokedBySubjectId));
    }
}
