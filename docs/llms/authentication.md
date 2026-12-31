---
domain: Authentication
packages: Authentication.Abstractions, Authentication, Authentication.InMemory, Authentication.PostgreSql, Authentication.SqlServer, Authentication.Identity, Authentication.AspNetCore
---

# Authentication

> First-party sign-in and session infrastructure for self-issuing APIs and OAuth/OIDC hosts: hashed purpose-bound challenges, encrypted TOTP authenticators with monotonic step tracking and single-use recovery codes, credential verifiers, single-row rotating sessions with HMAC counter refresh tokens, RFC 8693 `act` impersonation, RFC 9068 `at+jwt` JWT/JWKS issuance, flow policy, refresh-token cookies, path-scoped query-string JWT transport, and MVC and Minimal API step-up and same-origin CSRF gates.

## Orientation

`Headless.Authentication.*` is **not** an OAuth 2.0 authorization server or OIDC Identity Provider. It intentionally does **not** implement `/authorize`, `/token`, `/userinfo`, `/.well-known/openid-configuration`, PKCE, consent screens, client registration, token exchange, introspection, or protocol logout. Those stay with OpenIddict, Duende, Keycloak, or an external IdP.

Instead, Headless owns the security invariants of sign-in, challenges, sessions, and first-party JWTs behind opt-in capabilities registered through `services.AddHeadlessAuthentication(auth => ...)`:

### Where Headless fits with ASP.NET Core Identity

Core `Headless.Authentication.*` (`Abstractions`, core, `InMemory`, `PostgreSql`, `SqlServer`, `AspNetCore`) has **no** dependency on ASP.NET Core Identity and works with any user store.

When a host uses ASP.NET Core Identity (`AddIdentityCore<TUser>()` and optionally `Headless.Identity.Storage.EntityFramework`), **use both with a strict boundary** rather than extending Identity or replacing it:

| Responsibility | Owner |
| --- | --- |
| User aggregate in app `DbContext`, password hashing/rehash, password validators, lockout counters, external login links (`AspNetUserLogins`), WebAuthn passkeys | **ASP.NET Core Identity** (`AddIdentityCore<TUser>()`, bridged via `AddIdentityVerifiers<TUser>()`) |
| OTP / magic-link / invitation / contact challenges, encrypted TOTP & recovery codes, rotating sessions, JWT/JWKS, impersonation, step-up gates, refresh cookies, same-origin CSRF | **`Headless.Authentication.*`** (`AddChallenges`, `AddTotp`, `AddSessions`, `AddJwtTokens`, `AddAspNetCore`, `AddRefreshTokenCookie`, `AddSameOriginGuard`) |

### Where Headless fits with OAuth 2.0 and OIDC

| Scenario | Headless owns | Other owner |
| --- | --- | --- |
| **First-party API, SPA, mobile, or BFF** | Challenges, encrypted TOTP & recovery codes, verifiers, sessions, rotation, reuse detection, `at+jwt` JWT/JWKS, impersonation, step-up & same-origin CSRF gates, refresh-token cookies | Application endpoints, sign-in UX & policy |
| **OAuth/OIDC server (OpenIddict or Duende)** | Challenges (`AddChallenges`) and credential verifiers (`AddIdentityVerifiers<TUser>`, OTP, magic link) | Authorization server owns OAuth grants, clients, consent, access tokens, and refresh rotation |
| **External OAuth/OIDC IdP login (Google, Apple, Entra ID)** | Local `ICredentialVerifier<T>` mapping `(issuer, sub)` to `VerifiedSubject` and optional local `ISessionManager` session | OIDC client middleware / native SDK validates upstream protocol & signature |
| **OIDC resource-server microservice** | Optional authorization gates (`AddAspNetCore()` alone: `[RequiresStepUp]`, `[DisallowImpersonation]`) | Resource server's standard `AddJwtBearer` validates trusted issuer, audience, keys, and permissions |

## Agent Rules

- When pairing ASP.NET Core Identity with `Headless.Authentication.*`, keep Identity strictly as the user/password/lockout/passkey directory (`AddIdentityCore<TUser>()` + `AddIdentityVerifiers<TUser>()`). Do not use `SignInManager` cookie sign-in, `PhoneNumberTokenProvider`, `AuthenticatorTokenProvider`, or `AspNetUserTokens` for sessions, OTPs, or TOTP — use `IChallengeService`, `ITotpService` (`AddTotp()`), and `ISessionManager` instead.
- Feed every credential verifier (`ICredentialVerifier<TCredential>`) through `IAuthenticationFlowEvaluator.EvaluateAsync` and then the single `ISessionManager.IssueAsync` path on self-issuing hosts. `ISessionManager` does not run flow policy automatically, and verifiers must never mint sessions or tokens directly.
- Never enable `AddSessions` on an OpenIddict or Duende host. Call `IChallengeService` and `ICredentialVerifier<T>` from your custom grant or interactive login handler instead so refresh rotation is never duplicated.
- Do not compare challenge or session expiry against the host clock in application code. Relational stores evaluate expiry, idle deadlines, absolute deadlines (including `CustomAbsoluteExpiresAt`), and grace windows on the database clock.
- Leave `TenantId = null` on challenge verification (`VerifyAsync`, `VerifyOpaqueTokenAsync`, `VerifyByTargetAsync`) and session lookups (`GetAsync`, `RefreshAsync`) when sign-in runs before a tenant is ambient. Enter `ICurrentTenant.Change(result.Challenge.TenantId)` before touching tenant-owned EF Core entities so `GuardTenantWrites()` passes.
- Set `SubjectStamp` when you issue a challenge for a known account, and pass the account's current stamp when you verify it. Without it, a code requested before a password reset or a two-step change still works afterwards. ASP.NET Core Identity does not change the stamp when it locks an account, so check `IsLockedOutAsync` before you issue a session.
- Supply high-entropy server peppers (at least 32 characters) for `ChallengeOptions.Pepper` and `SessionOptions.Pepper` from secrets management, never hard-coded in source. Rotate peppers by moving the old pepper into `PreviousPeppers` and bumping `ActiveKeyId`.
- Register asymmetric signing keys (`AddRsaPemKey` with >= 2048-bit RSA or `AddECDsaPemKey` matching `ES256`/P-256, `ES384`/P-384, `ES512`/P-521) when external services validate tokens via JWKS. Symmetric keys (`AddSymmetricKey`: >= 32/48/64 UTF-8 bytes for `HS256`/`HS384`/`HS512`) are never exported in JWKS.
- Never auto-link an external OIDC login by email address alone, and never blindly import upstream roles or assurance levels into local claims. Bind external logins by `(issuer, sub)` and require explicit authenticated linking.
- Never set `JwtBearerOptions.EventsType` on a scheme registered with `AddHeadlessJwtBearer(...)`: ASP.NET Core replaces `options.Events` and would bypass liveness checks, so Headless fails fast at configuration time. Attach callbacks on `options.Events` instead.
- Put `UseAuthentication()` and `UseAuthorization()` after `UseRouting()` when using `[RequiresStepUp]`, `[DisallowImpersonation]`, `.RequireStepUp(...)`, or `.RequireNonImpersonatedSession()`.
- To commit a challenge, session, or TOTP write with your own rows, call `unit.Challenges`, `unit.Sessions`, or `unit.Totp`, not `IChallengeService`, `ISessionManager`, or `ITotpService`, which commit on their own inside your unit. See [Writing challenges, sessions, and TOTP inside a unit of work](#writing-challenges-sessions-and-totp-inside-a-unit-of-work).
- Before `unit.Totp.VerifyAsync` or `unit.Totp.ConfirmSetupAsync`, count the attempt on a limiter that commits on its own (for example `Headless.RateLimiting.IAttemptLimiter`). A failed code leaves no trace in the unit, so a caller could otherwise guess without limit.
- Run `resources provision` as a deploy step when using `UsePostgreSql` or `UseSqlServer`. Host startup verifies the tables and does not create them.

## Core Concepts

### Challenges

`IChallengeService` manages OTP codes, magic links, invitations, and contact verification codes in one store. Each challenge secret is hashed with `HMAC-SHA256(pepper, "{challengeId:N}|{purpose}|{secret}")`, bound to a `Purpose`, expires on the store clock, and is single-use. Attempt counting and consumption run in one atomic SQL `UPDATE` statement, so concurrent wrong guesses cannot exceed `MaxAttempts` and concurrent valid submissions produce strictly one winner.

- **Non-consuming preview:** `PeekAsync` and `PeekOpaqueTokenAsync` validate a challenge (including optional `ExpectedTarget`) without incrementing `Attempts` or consuming it (e.g., for invitation preview pages).
- **Listing a subject's challenges:** `ListForSubjectsAsync(ChallengeListQuery)` returns a `ChallengePage` of `ChallengeRecord` items, newest first, with `TotalCount` across pages. `Purpose` is required, and `SubjectIds` names 1 to 500 subjects in one call (for example the pending members on one page of a member list), never repeating one. A `null` `TenantId` matches every tenant, as the revoke calls do. By default only challenges that can still verify are listed: unconsumed, unrevoked, unexpired on the store clock, and below `MaxAttempts`. Set `IncludeEnded` for the rest. `Offset` and `Limit` (1 to 500, default 50) page the result. Records carry `Metadata` but never a secret, a hash, or the subject stamp, and a challenge issued without a `SubjectId` is never listed. The list reads committed rows on its own connection.
- **Revocation vs consumption:** superseded or explicitly revoked challenges (`RevokeByTargetAsync`, `RevokeBySubjectAsync`) stamp `RevokedAt` and return `ChallengeVerifyFailureReason.Revoked`, distinct from `AlreadyConsumed`. Passing `tenantId: null` to `RevokeByTargetAsync` or `RevokeBySubjectAsync` revokes across all tenants.
- **Deleting a subject's challenges:** `DeleteForSubjectsAsync(ChallengeDeleteRequest)` removes matching challenges outright regardless of state (active, consumed, revoked, or expired) and returns the number of rows deleted. `SubjectIds` names 1 to 500 distinct subjects; a challenge issued without a `SubjectId` is never deleted. `Purpose` is optional (`null` deletes every purpose for those subjects), and `TenantId` is optional (`null` matches every tenant, as the revoke calls do). Unexpired `ChallengePurpose.TotpReplay` markers are preserved on the store clock so deleting challenges cannot re-open a TOTP replay window; expired markers are deleted. Use `unit.Challenges.DeleteForSubjectsAsync` when erasure must commit or roll back with your own rows.
- **Target binding:** passing `ExpectedTarget` on verification fails with `ChallengeVerifyFailureReason.TargetMismatch` without mutating attempts or consuming the challenge.
- **Subject stamp binding:** a challenge issued with `ChallengeIssueRequest.SubjectStamp` verifies only when the verify request carries the same value in its own `SubjectStamp`. A different or missing stamp fails with `ChallengeVerifyFailureReason.SubjectStampChanged`; `VerifyAsync` counts it as an attempt and does not consume the challenge, and `PeekAsync` changes nothing. The secret is checked first, so a wrong code returns `InvalidSecret` whatever the stamp. A challenge issued without a stamp verifies whatever the value. Stores keep only a SHA-256 hash of the stamp (at most 256 characters). A stamp that is blank, longer, or malformed (surrounding whitespace, a NUL, an unpaired surrogate) throws `ArgumentException` on every call, for an unbound challenge too.
- **Superseding earlier challenges:** `InvalidateExistingForTarget` (default `true`) revokes earlier challenges for the same purpose, target, and tenant. `InvalidateExistingForSubject` (default `false`) revokes the subject's earlier challenges for the same purpose and tenant, whatever their target, and throws `ArgumentException` without a `SubjectId`. Both run in the transaction that inserts the new challenge, and a `null` tenant matches only challenges without one. On PostgreSQL and SQL Server a second issue for the same target or subject waits for an open unit that superseded it. Two accounts that take over each other's target at the same moment can still deadlock: `IChallengeService` retries, but on `unit.Challenges` the whole unit fails, so retry it. With `UseInMemory` two open units do not see each other's challenges, so both stay valid after they commit.

#### Sign in with a phone code

```csharp
// Request: bind the code to the account as it is now.
var user = await users.FindByPhoneAsync(phone, ct);

if (user is null)
{
    return; // Answer as if a code was sent, so the response does not reveal which numbers have an account.
}

var issued = await challenges.IssueAsync(new ChallengeIssueRequest
{
    Purpose = ChallengePurpose.SignInOtp,
    Target = phone,
    SubjectId = user.Id,
    SubjectStamp = user.SecurityStamp,
}, ct);

// Submit: load the account again and pass its current stamp. No account means no stamp, so a bound code is refused.
user = await users.FindByPhoneAsync(phone, ct);
var result = await otpVerifier.VerifyAsync(
    new OtpCredential { Target = phone, Code = code, SubjectStamp = user?.SecurityStamp },
    CredentialVerificationContext.Empty,
    ct);
```

`OtpCredential` and `MagicLinkCredential` both take `SubjectStamp`, and the verifiers report a changed stamp as `CredentialVerificationFailureReason.InvalidCredentials`. A magic-link handler needs the account before it verifies the token, so put the subject id in the link beside the token, load that account, and pass its stamp: a token issued for another account then fails too.

#### Change a phone number

Each code goes to the new number, so supersede per subject. Otherwise a code sent to an earlier number stays valid after the user asks for another one.

```csharp
var issued = await challenges.IssueAsync(new ChallengeIssueRequest
{
    Purpose = "phone_change",
    Target = newPhone,
    SubjectId = user.Id,
    SubjectStamp = user.SecurityStamp,
    InvalidateExistingForSubject = true,
}, ct);

var result = await challenges.VerifyAsync(new ChallengeVerifyRequest
{
    ChallengeId = challengeId,
    Purpose = "phone_change",
    Secret = code,
    ExpectedTarget = newPhone,
    SubjectStamp = user.SecurityStamp, // loaded for this request, not remembered from the first one
}, ct);
```

For an opaque token, pass a `ChallengeVerifyOpaqueTokenRequest` to `VerifyOpaqueTokenAsync` or `PeekOpaqueTokenAsync`. The overloads that take separate arguments carry no stamp, so they refuse a bound token.

**Verify:** in a test, issue with `SubjectStamp = "s1"`, verify with `"s2"`, and assert `SubjectStampChanged`; then verify with `"s1"` and assert success.

### Single-row rotating sessions

Each sign-in creates one row in `authentication_sessions` / `AuthenticationSessions` holding a 32-byte `session_salt`, `key_id`, originating `realm`, monotonic `generation` (starting at 1), `rotated_at`, `idle_expires_at`, immutable `absolute_expires_at`, `lifetime_class`, `allow_refresh`, `account_id`, `factor_proofs_json`, `metadata_json`, revocation audit columns (`revocation_detail`, `revoked_by_subject_id`), and optional impersonation binding. Refresh tokens are HMAC-signed counter tokens (`rt1.{sessionId:N}.{generation}.{keyId}.{mac}`), so no per-token child rows grow over time.

- **Realm isolation:** every session persists its originating `Realm` (`null` for the default realm). `RefreshAsync`, `StepUpAsync`, and `UpdateScopeAsync` enforce exact realm match before mutating or minting, so a refresh token from one trust domain can never mint a JWT in another. Explicit cross-realm transitions happen only through authorized `IImpersonationManager.StartAsync` (`TargetRealm`).
- **CAS rotation:** presenting the current generation increments `generation`, updates `key_id` to `SessionOptions.ActiveKeyId` (migrating refreshed sessions off retired `PreviousPeppers`), stamps `rotated_at` on the database clock, merges `DeviceMetadata` (including `Properties`) and `MetadataUpdates`, and slides `idle_expires_at` clamped to `absolute_expires_at`. `LifetimeClass`, `AbsoluteExpiresAt`, `Realm`, and `FactorProofs` always carry across rotation.
- **Pre-rotation validation & lifecycle hooks:** register `ISessionRefreshValidator` (`auth.AddRefreshValidator<T>()`) to run account/lockout/security-stamp checks after HMAC verification and before committing rotation (failing with `SessionRefreshFailureReason.ValidationRejected` without advancing `generation`, with an option to revoke). Validators do not run for a replayed token, so a refusal never hides a reuse. Register `ISessionLifecycleHook` (`auth.AddLifecycleHook<T>()`) to observe issuance, rotation, reuse revocation, and explicit single-session or bulk revocation; post-commit hook exceptions are logged and isolated so committed tokens and results are never discarded and remaining hooks still run.
- **Batch liveness, refresh-token logout, & bulk revocation:** call `ISessionManager.GetActiveIdsAsync` (or `ISessionStore.GetActiveIdsAsync`) to check liveness for a batch of candidate session IDs (including impersonator ancestor chains) on the store clock in bounded batches without N+1 queries. Call `ISessionManager.RevokeByRefreshTokenAsync` (or `unit.Sessions.RevokeByRefreshTokenAsync`) for cookie-backed logout endpoints when the access token may already have expired: it verifies the refresh token's HMAC against `SessionOptions` (including `PreviousPeppers`) without rotating or triggering reuse detection, atomically revokes the session regardless of realm (matching `RevokeAsync`) and cascades to active descendant impersonation sessions if active on the store clock, fires `ISessionLifecycleHook.OnRevokedAsync` for the revoked root session, and returns the revoked `SessionRecord` (or `null` when malformed, forged, unknown, already revoked, or expired, leaving already-expired rows untouched). `RevokeAllForSubjectAsync` (standalone and on `unit.Sessions`) revokes matching active sessions and their active descendant impersonation sessions while leaving already-expired sessions untouched (on PostgreSQL and SQL Server it waits behind concurrent refresh rotations, including ancestor impersonator refreshes; see **Which unit joins** for in-memory), returns the active sessions transitioned to revoked (`IReadOnlyList<SessionRecord>`, including each session's `RevocationReason`, `RevocationDetail`, and `RevokedAt`, excluding already-revoked and expired sessions), and notifies `ISessionLifecycleHook.OnRevokedAsync` for each returned session.
- **Grace window:** presenting `generation - 1` within `SessionOptions.GraceWindow` follows `SessionOptions.GracePolicy`: `SessionGracePolicy.Reissue` returns the current generation's refresh token and a fresh access JWT without advancing `generation` or extending `rotated_at`; `SessionGracePolicy.Conflict` returns `SessionRefreshFailureReason.ConcurrentRefreshConflict` (map to HTTP 409) without revoking the chain.
- **Reuse detection:** presenting any older generation, or `generation - 1` outside `GraceWindow`, atomically revokes the entire session chain (and cascades `ParentSessionRevoked` to all descendant impersonation sessions up to depth 8), returns `SessionRefreshFailureReason.TokenReuseDetected`, and populates `SessionRefreshResult.Session` for security audit logging.
- **Scope switching & history:** `UpdateScopeAsync` updates `TenantId`, `AccountId`, `AccountType`, and `Metadata` on an active chain while preserving `AbsoluteExpiresAt`, `Realm`, and `FactorProofs`. `ListForSubjectAsync` returns paginated active and ended/revoked sessions (`SessionListQuery`), and `PurgeExpiredAsync` respects `SessionOptions.RevokedRetention` for both expired and revoked rows.
- **Per-request duration validation:** custom idle and absolute session lifetimes, `ImpersonationStartRequest.Duration`, and `IChallengeStore.TryAcquireReplayMarkerAsync` windows must be at least 1 microsecond after microsecond truncation, and `SessionRefreshRequest.CustomGraceWindow` must be `TimeSpan.Zero` or between 1 microsecond and 5 minutes; out-of-range values throw `ArgumentOutOfRangeException` before any store write (so a refused refresh leaves the session unrotated and unrevoked).

### Factor categories, assurance levels, and step-up

Each `AuthenticationMethodProof` records `Method`, `AssuranceLevel`, `ProvedAt`, and `AuthenticationFactorCategory` (`Knowledge`, `Possession`, `Inherence`, `MultiFactor`, `Metadata`, or `None` inferred from built-in method names).

- **No single-factor MFA bypass:** delivery channels (`sms`, `email`), key-storage descriptors (`hwk`, `swk`), and `mfa` carry `AuthenticationFactorCategory.Metadata` when paired with a primary factor and never count as an independent factor. A single SMS OTP (`otp` + `sms`), a non-user-verified passkey (`fido` + `hwk`/`swk`), a standalone TOTP proof (`totp`), and a standalone recovery code (`recovery_code`) each remain `AssuranceLevel.Aal1`. Combining two distinct factor categories (e.g., `pwd` + `totp`, `pwd` + `recovery_code`, or `pwd` + SMS `otp`) elevates `AssuranceLevel` to `Aal2` and causes `JwtAccessTokenIssuer` to emit `acr: "aal2"` and `amr: [..., "mfa"]`. A user-verified passkey (`IsUserVerified = true`) satisfies `Aal2` (`MultiFactor`); `Aal3` is reserved for explicit hardware-attestation policy.
- **Per-factor freshness:** `IAuthenticationFlowEvaluator`, `[RequiresStepUp]`, and `.RequireStepUp(...)` measure `MaxAge` strictly from when the qualifying factor was last proved, never from session creation or last refresh. A `MaxAge` of zero or less throws `ArgumentOutOfRangeException` where it is set or evaluated, and a proof without a time never counts as fresh. In store-backed mode (`StepUpValidationMode.StoreWhenAvailable`), `StepUpAuthorizationHandler` reads authoritative per-factor timestamps via `ISessionStore.GetActiveAsync` and binds the session to the token's `sub` and `iss`. In stateless claim mode (`StatelessClaimsOnly` or no `ISessionStore`), scalar OIDC `auth_time` cannot distinguish which method in a multi-factor `amr` array was proved recently, so factor-specific `MaxAge` checks over multiple non-metadata `amr` values fail closed (as do missing or future `auth_time` values).
- **Step-up & downgrade:** `ISessionManager.StepUpAsync` merges newly proved factors onto the active session and optionally issues a fresh access JWT (`MintAccessToken = true` by default) without re-exposing the refresh token; `ReplaceFactorProofsAsync` replaces the proof set when factors are downgraded (e.g., MFA disabled).

### Encrypted TOTP authenticators and single-use recovery codes

Enable `auth.AddTotp(...)` (requires `Headless.Encryption`'s `IFieldEncryptor` and a storage provider) for first-class RFC 6238 TOTP and single-use recovery codes independent of ASP.NET Core Identity:

- **Encrypted secrets at rest & globally unique subjects:** `ITotpService.BeginSetupAsync` generates a 160-bit Base32 shared key and encrypts it with `IFieldEncryptor` under `TotpOptions.EncryptionPurpose` (`"Headless.Authentication.TotpSecret"`) and `TotpOptions.EncryptionScope` (`FieldContext.HostScope`) with `Binding = UTF8(subjectId)`, so a ciphertext row copied to another subject cannot decrypt. Subject identifiers stored in `ITotpStore` must be globally unique across tenants and realms (or prefixed by tenant/realm by the caller).
- **Atomic session-bound pending setup & enrollment binding:** `BeginSetupAsync` runs as one atomic store operation: concurrent first requests from the same `SessionId` and `TenantId` share the single winning secret (`ReusedPendingSetup = true`), another session or tenant rotates to a fresh `EnrollmentId` and secret, and calling `BeginSetupAsync` on a confirmed authenticator throws `InvalidOperationException`. Confirmation and step advancement both fence on `EnrollmentId` so a superseded or re-enrolled secret can never be activated or mutated by an older code.
- **Monotonic step replay guard (RFC 6238 §5.2):** `ConfirmSetupAsync` confirms on the store clock, records `LastUsedStep`, and returns 10 formatted 80-bit recovery codes once (only subject-bound SHA-256 digests are persisted). `ICredentialVerifier<TotpCredential>` rejects non-portable `SubjectId` inputs before querying storage, enforces `CredentialVerificationContext.TenantId` when non-null, verifies within `±AllowedDriftSteps` (default `±1`) in constant time, and atomically advances `LastUsedStep` (`WHERE enrollment_id = @EnrollmentId AND last_used_step IS NULL OR last_used_step < @Step`), blocking exact replays and older drift steps under concurrency.
- **Atomic recovery codes:** `ICredentialVerifier<RecoveryCodeCredential>` rejects non-portable `SubjectId` inputs, enforces `CredentialVerificationContext.TenantId` when non-null before consuming a code, normalizes case, spaces, and hyphens, locks the confirmed authenticator, deletes one matching hash, and returns the confirmed enrollment's tenant atomically in one transaction. `RegenerateRecoveryCodesAsync` replaces all codes inside one transaction; `DisableAsync` deletes the parent authenticator and relies on `ON DELETE CASCADE` to keep a strict `Authenticators -> RecoveryCodes` lock order.
- **Integration with `AddIdentityVerifiers<TUser>` & standalone rate limiting:** when both `AddTotp()` and `AddIdentityVerifiers<TUser>()` (default or keyed realm) are enabled — in either registration order, including across separate `AddHeadlessAuthentication` calls — Headless automatically wraps encrypted TOTP and recovery-code verification with ASP.NET Core Identity user lookup, `SignInManager.CanSignInAsync`, lockout checks, `AccessFailedAsync` / `ResetAccessFailedCountAsync` accounting, and `IIdentitySubjectMapper<TUser>` role/account mapping. `unit.Totp` does none of this; see [Writing challenges, sessions, and TOTP inside a unit of work](#writing-challenges-sessions-and-totp-inside-a-unit-of-work). Standalone non-Identity hosts calling `AddTotp()` must enforce attempt quotas (for example with `Headless.RateLimiting.IAttemptLimiter`) in front of TOTP and recovery-code endpoints.

### Impersonation and liveness

`IImpersonationManager.StartAsync` returns a typed `ImpersonationStartResult` and creates a `ShortLived` impersonation session bound to the administrator's session chain identifier (`ImpersonatorSessionId`), not to a single refresh generation, with `AbsoluteExpiresAt` capped to the parent session's `AbsoluteExpiresAt`. By default, impersonation sessions set `AllowRefresh = false` and start with empty `FactorProofs` (`CopyImpersonatorFactorProofs = false`) so impersonation tokens stay short-lived and cannot pass target-user step-up gates unless explicitly opted in. Rotating the administrator's own session keeps active impersonations alive; revoking the administrator's chain (or any ancestor in a multi-hop chain up to depth 8) cascades `ParentSessionRevoked` to every descendant, and active session listings, scope updates, and factor-proof updates require the entire ancestor chain to be active. `IImpersonationManager.StopAsync` verifies the target is an impersonation session (leaving regular sessions untouched) and validates any supplied `impersonatorSubjectId` as a portable key. Issued access tokens carry an RFC 8693-shaped nested `act` JSON claim (conveying actor history; Headless does not implement RFC 8693 token exchange or `may_act`).

By default, `AddHeadlessJwtBearer` validates normal access tokens statelessly, automatically calls `ISessionStore.IsActiveAsync` on incoming requests carrying an `act` claim, and provides `HeadlessAuthenticationAspNetCoreOptions.ValidateSessionLivenessOnAllRequests = true` to check `sid` liveness on every request. Use `[DisallowImpersonation]` (MVC) or `.RequireNonImpersonatedSession()` (Minimal API) to block impersonated callers on sensitive endpoints.

### JWT profile and multi-realm hosts

`JwtAccessTokenIssuer` emits signed JWT access tokens typed with `typ: "at+jwt"` (RFC 9068, configurable via `JwtTokenOptions.TokenType`) containing `iss`, `aud`, `sub`, `user_id`, `sid`, `jti`, `iat`, optional `nbf`, `exp` (clamped to the session's remaining lifetime aligned to `TimeProvider` when the session came from a store with its own clock, so host/DB skew or a leading `FakeTimeProvider` succeeds while genuinely expired sessions are refused), `acr`, `amr` (JSON array), `auth_time` (numeric Unix seconds), optional `tenant_id` / `account_id` / `account_type`, and optional nested `act`. Unlike a full OAuth 2.0 RFC 9068 authorization server, Headless does not invent `client_id` or `scope` claims automatically — add them through `IClaimsEnricher` if your deployment uses them. Identity `SecurityStamp` is never emitted in JWT payloads; keep it server-side for `ISessionRefreshValidator`.

Hosts serving distinct trust domains (e.g., tenant users and platform administrators) register isolated realms side by side:

- Call `auth.AddJwtRealm("admin", j => ...)` alongside `auth.AddJwtTokens(...)`, pass `Realm = "admin"` on `SessionIssueRequest` / `SessionRefreshRequest` / `SessionStepUpRequest` / `ImpersonationStartRequest.TargetRealm`, wire `.AddHeadlessJwtBearer("AdminBearer", realm: "admin")`, and expose `app.MapHeadlessJwks("/admin/.well-known/jwks.json", realm: "admin")`.
- Call `auth.AddIdentityVerifiers<AdminUser>("admin")` to register keyed `ICredentialVerifier<PasswordCredential>`, `ICredentialVerifier<TotpCredential>`, and `ICredentialVerifier<PasskeyCredential>` resolved via `[FromKeyedServices("admin")]`.
- Call `auth.AddRefreshTokenCookie("admin", o => o.Name = "__Host-admin_session")` when browsers sign in to both realms from one origin, so signing in to, refreshing, or signing out of one realm leaves the other's cookie alone. See [refresh-token cookies](#refresh-token-cookies).

## Integration Recipes

### Recipe 1: First-party self-issuing host (API, SPA, mobile, BFF)

```csharp
// In your sign-in endpoint: verify -> evaluate flow policy -> issue session.
var verified = await passwordVerifier.VerifyAsync(
    new PasswordCredential { Identifier = req.Email, Password = req.Password },
    new CredentialVerificationContext { TenantId = tenantId },
    ct
);
if (!verified.Succeeded || verified.Subject is null)
{
    return Results.Unauthorized();
}

var decision = await flowEvaluator.EvaluateAsync(
    new FlowEvaluationContext
    {
        Subject = verified.Subject,
        Roles = verified.Subject.Roles,
        AccountType = verified.Subject.AccountType,
        TenantId = verified.Subject.TenantId,
    },
    ct
);
if (decision.Decision == FlowDecision.RequiresMfa)
{
    // Issue a short-lived MFA challenge or pending step-up flow instead of full session.
    return Results.Accepted("/auth/mfa", new { mfaRequired = true });
}
if (!decision.IsAllowed)
{
    return Results.Forbid();
}

var issued = await sessionManager.IssueAsync(
    new SessionIssueRequest
    {
        Subject = verified.Subject,
        LifetimeClass = req.RememberMe ? SessionLifetimeClass.Persistent : SessionLifetimeClass.Standard,
        DeviceMetadata = new SessionDeviceMetadata { IpAddress = ip, UserAgent = ua },
    },
    ct
);
```

- **Token custody:** browser SPAs should keep refresh tokens in a server-side BFF or `HttpOnly; Secure; SameSite=Strict` (or `Lax`) cookie via `IRefreshTokenCookie` (`auth.AddRefreshTokenCookie(...)`) paired with `[RequireSameOrigin]` / `.RequireSameOrigin()` (`auth.AddSameOriginGuard(...)`); mobile apps should store refresh tokens in Keychain / Keystore.
- **Claims on refresh:** on `RefreshAsync`, `ClaimsEnrichmentContext.Subject` is `null` (only `Session` is loaded). Load current roles, permissions, and account status from your user store inside `ISessionRefreshValidator` (to block locked/deleted/stamp-changed users before generation increments) and `IClaimsEnricher` (to rebuild fresh claims on every rotated access JWT).
- **Grace policy trade-off:** use `SessionGracePolicy.Reissue` when multi-tab browser clients can race refresh calls; use `SessionGracePolicy.Conflict` (HTTP 409) when clients serialize refresh locally and retry with the winning token.

### Recipe 2: Underneath an OAuth/OIDC authorization server (OpenIddict / Duende)

Enable **only** challenges, storage, and verifiers — never `AddSessions` or `AddJwtTokens`:

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddChallenges(c => c.Pepper = builder.Configuration["Auth:ChallengePepper"]!);
    auth.AddIdentityVerifiers<AppUser>();
});
```

In an OpenIddict custom grant (or interactive login endpoint — prefer Authorization Code + PKCE for browser/mobile interactive flows):

1. Authorize the OAuth client and grant type (`AllowCustomFlow("urn:myapp:otp")`) in OpenIddict first.
2. Call `ICredentialVerifier<OtpCredential>.VerifyAsync(...)` **once** (never call `IChallengeService.VerifyAsync` separately or the single-use challenge will be consumed twice).
3. Run your local eligibility/lockout checks and `IAuthenticationFlowEvaluator.EvaluateAsync(...)`.
4. Build the `ClaimsPrincipal` from `result.Subject`, assign granted scopes/resources (`principal.SetScopes(...)`, `principal.SetResources(...)`), set explicit OpenIddict claim destinations (`principal.SetDestinations(...)`), and call `Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)`.
5. On Duende IdentityServer, call the same verifiers inside `IExtensionGrantValidator` or your interactive login page. On Keycloak, keep credential checks behind Keycloak's Java `Authenticator` SPI or an independently authenticated service boundary.

### Recipe 3: External OAuth/OIDC IdP login (Google, Apple, Microsoft / Entra ID)

Let ASP.NET Core's OIDC middleware (or validated native ID-token verification) validate the upstream signature, pinned issuer/metadata, audience, `azp` (where applicable), expiry, `nonce`, and `state`, then wrap the verified upstream identity in a custom `ICredentialVerifier<T>`:

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddSessions(s => s.Pepper = sessionPepper);
    auth.AddJwtTokens(/* ... */);
    auth.AddVerifier<ExternalOidcCredential, ExternalOidcCredentialVerifier>();
});
```

Inside `ExternalOidcCredentialVerifier.VerifyAsync`:

1. Look up the local user strictly by a unique `(Issuer, ExternalSubject)` key (OIDC Core §5.7).
2. **Never auto-link by email** — even `email_verified: true` from an arbitrary IdP can enable pre-hijacking unless the user explicitly links the provider while already authenticated locally.
3. Map local roles, tenant, and account status from your own database; never blindly copy upstream `roles`, `acr`, or `amr`.
4. Return a `VerifiedSubject` with `AuthenticationMethodNames.External` (`AssuranceLevel.Aal1`) and feed it into `IAuthenticationFlowEvaluator` and `ISessionManager.IssueAsync`.

### Recipe 4: Resource-server microservice validating Headless JWTs

A downstream microservice does **not** need `AddJwtTokens` or a database connection to `authentication_sessions`. Configure ordinary ASP.NET Core `AddJwtBearer` against the issuing service's JWKS endpoint, and optionally call `AddAspNetCore()` alone if you want `[RequiresStepUp]` / `[DisallowImpersonation]`:

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.AddAspNetCore(o => o.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly);
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            "https://auth.example.com/.well-known/jwks.json",
            new JwksOnlyConfigurationRetriever(), // fetches JWKS JSON into OpenIdConnectConfiguration.JsonWebKeySet
            new HttpDocumentRetriever()
        );
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = "https://auth.example.com",
            ValidateAudience = true,
            ValidAudience = "orders-api",
            ValidTypes = [JwtTokenOptions.DefaultTokenType], // "at+jwt"
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            NameClaimType = UserClaimTypes.Name,
            RoleClaimType = UserClaimTypes.Roles,
        };
    });
```

- **JWKS without OIDC discovery:** `MapHeadlessJwks()` publishes RFC 7517 `application/jwk-set+json` only (not `/.well-known/openid-configuration`). Point your resource server at the JWKS URL directly or host a discovery document if external OIDC clients require one.
- **Zero-downtime key rotation:** follow publish-before-sign: (1) add the new key with `IsActive = false` so JWKS publishes it and wait at least the JWKS `Cache-Control` `max-age` (default 300s) + refresher interval; (2) switch `IsActive = true` on the new key (`IOptionsMonitor` reloads live without restarting); (3) retain the old key with `IsActive = false` for at least `AccessTokenLifetime + ClockSkew + JWKS cache` before removing it.
- **Offline revocation & `amr` notes:** offline JWT validation cannot see mid-lifetime session revocations until `exp` (keep `AccessTokenLifetime` short, or check `ISessionStore` when immediate revocation is required). Note that `pwd`, `otp`, `hwk`, `swk`, `mfa`, `sms` are RFC 8176 values, whereas `totp`, `link`, `fido`, `email`, and `ext` are Headless-defined `amr` identifiers. OIDC `auth_time`/`max_age` reflects the latest authentication event overall, not per-factor freshness; use store-backed `StepUpValidationMode.StoreWhenAvailable` whenever per-factor `MaxAge` matters.

## Writing challenges, sessions, and TOTP inside a unit of work

`IChallengeService`, `ISessionManager`, and `ITotpService` commit each call on their own connection, even while you hold a unit of work. When a challenge, session, or TOTP write must commit or roll back with your own rows, make it through the unit: `unit.Challenges`, `unit.Sessions`, and `unit.Totp` (namespace `Headless.UnitOfWork`, added by `Headless.Authentication.Abstractions`, registered by `AddChallenges`, `AddSessions`, and `AddTotp`).

```csharp
// Suspend a user: the status change and the revocation commit together.
await factory.RunAsync(db, async (unit, ct) =>
{
    var user = await db.Users.SingleAsync(x => x.Id == userId, ct); // loaded in the block: RunAsync refuses a context that already tracks it
    user.Suspend();
    await db.SaveChangesAsync(ct);
    await unit.Sessions.RevokeAllForSubjectAsync(user.Id, reason: SessionRevocationReason.AdminRevoked, cancellationToken: ct);
}, ct);
```

**Verify:** in a test, throw after the `unit.Sessions` call inside `RunAsync` and assert `ISessionManager.IsActiveAsync` still returns `true`.

| Operation | Joins a unit through | Always commits on its own |
| --- | --- | --- |
| Issue a challenge | `unit.Challenges.IssueAsync` | |
| Revoke challenges | `unit.Challenges.RevokeByTargetAsync`, `RevokeBySubjectAsync` | |
| Delete a subject's challenges | `unit.Challenges.DeleteForSubjectsAsync` | |
| Verify a challenge by id, opaque token, or target | `unit.Challenges.VerifyAsync`, `VerifyOpaqueTokenAsync`, `VerifyByTargetAsync` | |
| Peek or list challenges, acquire a replay marker | | `IChallengeService`, `IChallengeStore` |
| Issue a session | `unit.Sessions.IssueAsync` | |
| Update a session's scope or metadata | `unit.Sessions.UpdateScopeAsync` | |
| Revoke one session, revoke by refresh token, or revoke all of a subject's sessions | `unit.Sessions.RevokeAsync`, `RevokeByRefreshTokenAsync`, `RevokeAllForSubjectAsync` | |
| Refresh a session | `unit.Sessions.RefreshAsync` | |
| Step up, replace factor proofs | `unit.Sessions.StepUpAsync`, `ReplaceFactorProofsAsync` | |
| Start or stop impersonation | | `IImpersonationManager` |
| Confirm or disable TOTP, regenerate recovery codes | `unit.Totp.ConfirmSetupAsync`, `DisableAsync`, `RegenerateRecoveryCodesAsync` | |
| Use a TOTP code or a recovery code | `unit.Totp.VerifyAsync` | |
| Start a TOTP setup, read the TOTP status | | `ITotpService` |

- **Verify a challenge in the unit that acts on it.** `unit.Challenges.VerifyAsync`, `VerifyOpaqueTokenAsync`, and `VerifyByTargetAsync` consume the challenge in the unit: when your later write fails and the unit rolls back, the same code verifies again. `IChallengeService` verification consumes at once, so a failed later write spends the code. Other verifiers of that challenge, `IChallengeService` included, wait until the unit ends, so verify after slow work, and never verify the same challenge through `IChallengeService` while your unit holds it.
- **A wrong code stays counted.** A verify in a unit that fails with `InvalidSecret` or `SubjectStampChanged` counts the attempt in the unit and, when the unit fails, counts it again on the store's own connection, so a rollback never gives a guesser another try. A rehearsal pass is not counted again, because the block runs again and counts it itself. Counting is at least once: a process that stops between the rollback and the recount loses that one attempt, and a unit whose commit is in doubt, or that is retried after a failed commit, can count it twice. A successful verify the unit rolls back refunds nothing and costs nothing.

  ```csharp
  // Confirm a contact: the consumption and the person's update commit together.
  var confirmed = await factory.RunAsync(db, async (unit, ct) =>
  {
      var verified = await unit.Challenges.VerifyAsync(request, ct);

      if (!verified.Succeeded)
      {
          await unit.RollbackAsync(); // the wrong guess still counts
          return false;
      }

      var person = await db.People.SingleAsync(x => x.Id == verified.Challenge!.SubjectId, ct);
      person.ConfirmEmail(verified.Challenge.Target);
      await db.SaveChangesAsync(ct);
      return true;
  }, ct);
  ```
- **Deliver a challenge secret only once the unit commits.** Send it after `RunAsync` returns, or publish it through `unit.Outbox`. The challenge's lifetime starts at the `IssueAsync` call, not at the commit.
- **Hand out tokens after the commit.** Send the refresh token to the client only once the unit commits: a client that presents a token from a rolled-back refresh looks like a replay and loses its session. Mint the access token then too. `unit.Sessions.IssueAsync` and `RefreshAsync` return the session and its refresh token but no access token, because a signed token stays valid after a rollback. `AccessTokenLifetime` and `AdditionalClaims` on the request, and `MintAccessToken` on a step-up or scope update, have no effect in a unit: pass them to `IAccessTokenIssuer` instead, with `IsRefresh = true` after a refresh.

  ```csharp
  var issued = await factory.RunAsync(db, async (unit, ct) =>
  {
      db.Users.Add(new User { Id = userId }); // created inside, because the block can run again
      await db.SaveChangesAsync(ct);
      return await unit.Sessions.IssueAsync(new SessionIssueRequest { Subject = subject }, ct);
  }, ct);

  var accessToken = await accessTokenIssuer.IssueAsync(
      new AccessTokenIssueRequest { Session = issued.Session, Subject = subject, Realm = issued.Session.Realm },
      ct
  );
  ```

- **Refresh in a unit when your own rows decide.** An `ISessionRefreshValidator` reads your account before the rotation commits on another connection, so a suspension can land between the two. Pass a guard to `unit.Sessions.RefreshAsync` that locks and checks the account in the same transaction:

  ```csharp
  var refreshed = await factory.RunAsync(db, (unit, ct) =>
      unit.Sessions.RefreshAsync(
          new SessionRefreshRequest { RefreshToken = token },
          async (context, ct) =>
          {
              // The update locks the row until the unit ends, so a suspension waits for this refresh and then revokes it.
              var active = await db.Accounts
                  .Where(x => x.Id == context.Session.AccountId && x.Status == AccountStatus.Active)
                  .ExecuteUpdateAsync(x => x.SetProperty(a => a.LastSeenAt, clock.GetUtcNow()), ct);

              return active == 1
                  ? SessionRefreshValidationResult.Allow()
                  : SessionRefreshValidationResult.Reject("suspended");
          },
          ct
      ), ct);

  if (!refreshed.Succeeded)
  {
      return Results.Unauthorized();
  }

  var refreshedAccessToken = await accessTokenIssuer.IssueAsync(
      new AccessTokenIssueRequest
      {
          Session = refreshed.Session!,
          Realm = refreshed.Session!.Realm,
          IsRefresh = true,
      },
      ct
  );
  ```

  **Verify:** in a test, return `Reject(...)` from the guard, assert `FailureReason` is `ValidationRejected`, and assert the same refresh token still succeeds afterwards.

  - The order is: verify the token, run registered validators, run the guard, lock the session, check it again, rotate it. Lock your rows before the session everywhere, for example update the account before `RevokeAllForSubjectAsync`, so two units cannot deadlock.
  - The guard's `context.Session` was read without a lock. The guard can allow a refresh that then fails because the session expired, rotated, or moved to another tenant, account, or account type meanwhile, so check the result. A change to the session's metadata does not fail the refresh: check a key you depend on again in `refreshed.Session` before you commit.
  - A refusal is a returned result, not an exception, and `SessionRefreshResult` is not a failed `Result`, so a block that returns it commits. `Reject(..., revokeSession: true)` revokes in the unit. When the unit rolls back, for example because the block turned the refusal into a failed `Result`, a callback applies the revocation again on its own connection.
  - A second refresh of the same session waits until the unit ends, then follows the grace policy.
  - What the guard wrote commits with the unit even when the refresh then fails. If that is wrong for you, return a failed `Result` from the block when `Succeeded` is `false`: the unit rolls back, and a revocation still applies.
  - Registered validators run in a new service scope on their own connection. Do not change a row they read earlier in the same unit. The new scope carries no scoped state of the caller, and a validator's `revokeSession: true` revokes in the unit, as the guard's does, and is applied again when the unit rolls back.
  - The unit must own its transaction (`RunAsync`). `RefreshAsync` throws `InvalidOperationException` in a unit from `factory.Enlist(connection, transaction)` or a domain-event handler during a save, because a replay could not stay revoked if your transaction rolled back.
- **A revocation the refresh decided survives a rollback.** A replayed token runs neither the validators nor the guard, and revokes the session in the unit. So does a refusal with `revokeSession: true` from the guard or a validator. When the unit rolls back, a callback applies the revocation again on its own connection and then calls the lifecycle hook (`OnReuseDetectedAsync` for a replay, `OnRevokedAsync` for a refusal). It applies even when the guard decided on a row the same unit wrote and rolled back. If the block replays after such a refusal, the replay finds the session revoked and gets `Revoked` instead of the refusal. A process that stops between the rollback and the callback loses the revocation until the token is presented again. To avoid the gap, commit the unit after `TokenReuseDetected` or a refusal that revokes: return the `SessionRefreshResult` itself, and turn it into an error after `RunAsync`.
- **Approve an action with a TOTP code in the unit that performs it.** `unit.Totp.VerifyAsync` always records the code as used, so one code cannot approve two actions, even from two open units. If the unit rolls back, the user can submit the same code again until its time window ends, or the same recovery code.

  ```csharp
  // Outside the unit: a rollback must not give the attempt back.
  var attempt = await limiter.AcquireAsync("transfer-totp", userId, quota, ct);
  attempt.ThrowIfRejected();

  var approved = await factory.RunAsync(db, async (unit, ct) =>
  {
      var verified = await unit.Totp.VerifyAsync(new TotpCredential { SubjectId = userId, Code = code }, cancellationToken: ct);

      if (!verified.Succeeded)
      {
          return false;
      }

      var transfer = await db.Transfers.SingleAsync(x => x.Id == transferId, ct);
      transfer.Approve();
      await db.SaveChangesAsync(ct);
      return true;
  }, ct);

  if (approved)
  {
      await limiter.ResetAsync(attempt, ct);
  }
  ```

  `limiter` is an `IAttemptLimiter` from [rate-limiting.md](rate-limiting.md). **Verify:** in a test, throw after the `unit.Totp.VerifyAsync` call and assert that the same code succeeds in a second unit, then assert that a third unit gets `CredentialVerificationFailureReason.ReplayDetected`.
- **Show recovery codes only once the unit commits.** After a rollback, the codes `ConfirmSetupAsync` or `RegenerateRecoveryCodesAsync` returned do not exist.
- **`unit.Totp` skips the ASP.NET Core Identity checks.** `AddIdentityVerifiers<TUser>` wraps only `ICredentialVerifier<T>`, so check lockout and `CanSignInAsync` yourself before the unit, and call `ResetAccessFailedCountAsync` after it commits: a password-only sign-in does not clear the count of an account with a second factor. Count a failure with `AccessFailedAsync` after the unit ends: on the unit's `DbContext`, a rollback erases the count and the account never locks out, and a block that returns a failed `Result` rolls back. See the next rule. The returned `VerifiedSubject` has no Identity roles or claims, because `IIdentitySubjectMapper<TUser>` does not run.
- **Store a failed sign-in, then answer with the error.** A block that writes the attempt and returns a failed `Result` rolls the attempt back with everything else. Return the outcome as a value, let the block commit, and turn it into an error after it:

  ```csharp
  var signedIn = await factory.RunAsync(db, async (unit, ct) =>
  {
      var verified = await unit.Totp.VerifyAsync(new TotpCredential { SubjectId = userId, Code = code }, cancellationToken: ct);
      db.SignInAttempts.Add(new SignInAttempt(userId, verified.Succeeded, clock.GetUtcNow()));
      await db.SaveChangesAsync(ct);
      return verified.Succeeded; // a value, so the block commits the attempt either way
  }, ct);

  return signedIn ? Result.Success : Error.Unauthenticated();
  ```

  **Verify:** in a test, submit a wrong code, and assert that the caller gets the error and the attempt row is stored. The general rule is in [unit-of-work.md § Return an error from a block](unit-of-work.md#return-an-error-from-a-block).
- **Keep the unit short.** The rows it wrote stay locked until it ends, and so does the authenticator row that `unit.Totp` checks a code against, even when the code is wrong. Checking a subject without an authenticator locks nothing. Do not call `IChallengeService`, `ISessionManager`, or `ITotpService` on a row the same live unit wrote: the call uses another connection, so it misses the change or waits for a unit that is waiting for it, until the command timeout.
- **Revoking all sessions does not stop a concurrent sign-in.** A session another transaction creates after the revoke stays active. On a password change or suspension, also reject the old security stamp or status in an `ISessionRefreshValidator`.
- **Lifecycle hooks run after the commit.** `ISessionLifecycleHook.OnIssuedAsync`, `OnRotatedAsync`, and `OnRevokedAsync` run in a new service scope once the unit commits (including one `OnRevokedAsync` notification per session revoked by `unit.Sessions.RevokeAllForSubjectAsync`, with its effective reason and detail). After a rollback only two run, once the revocation is applied again: `OnReuseDetectedAsync` for a replayed token, and `OnRevokedAsync` for a refusal that asked to revoke. Both also run after a commit that threw `UnitOfWorkInDoubtException`, once the revocation is found or applied. A process that dies between the commit and the hook loses the call, so publish work that must happen through `unit.Outbox`. As with `ISessionManager`, updating a scope calls no hook.
- **Which unit joins.** With PostgreSQL and SQL Server: a unit with a live transaction on the database the store is configured for, whether from EF (`RunAsync(db, …)`) or raw ADO.NET (`RunAsync(connection, …)`). With `UseInMemory`: a unit without a database (`RunAsync(operation, ct)`), whose writes apply at the commit, before any of its `OnCompleted` callbacks run. A revoke from outside does not wait for such a unit as it does on a database: it applies at once and wins over the unit's rotation. `RevokeByRefreshTokenAsync` and `RevokeAllForSubjectAsync` count a session whose refresh another open unit has not yet committed as active until its absolute expiry, so they revoke it even when that unit then rolls back and leaves the session idle-expired. Any other unit throws `InvalidOperationException` before a write, and stays usable.
- **Replay.** Inside an owned `RunAsync` block the writes replay with the block. In an observed unit, such as a domain-event handler during a `HeadlessDbContext` save, the first write calls `IUnitOfWork.PreventRetry(reason)`. A TOTP code refused before any write leaves the save replayable.
- **Custom stores.** A custom `IChallengeStore` must keep `ChallengeStoreCreateRequest.SubjectStampHash`, compare it on every verify and peek, and honor `InvalidateExistingForSubject` in the create transaction. A custom `IChallengeStore`, `ISessionStore`, or `ITotpStore` joins a unit by also implementing `IEnlistableChallengeStore`, `IEnlistableSessionStore`, or `IEnlistableTotpStore`. `ValidateEnlistment` refuses an unusable unit, and each `*EnlistedAsync` member writes only on the unit's connection and transaction and never commits. `IEnlistableChallengeStore.VerifyAndConsumeEnlistedAsync` and `VerifyAndConsumeByTargetEnlistedAsync` must keep the challenge locked against other verifiers until the unit ends and report the challenge they counted a failed attempt on in `ChallengeStoreVerifyOutcome.FailedAttemptChallengeId`; `CountFailedAttemptAsync` is the one member that commits on its own, and runs after the unit failed. `IChallengeStore.ListForSubjectsAsync` receives a validated query and must apply the same active filter and newest-first order. `IChallengeStore.DeleteForSubjectsAsync` and `IEnlistableChallengeStore.DeleteForSubjectsEnlistedAsync` receive a validated request and must delete matching rows regardless of state while preserving unexpired `ChallengePurpose.TotpReplay` markers on the store clock. Without the interface, calls on `unit.Challenges`, `unit.Sessions`, and `unit.Totp` throw `InvalidOperationException` naming it. Register an enlistable store as a singleton: with a scoped or transient `ISessionStore`, `ITotpStore`, or `IFieldEncryptor`, `ISessionManager` and `ITotpService` work, and `unit.Sessions` and `unit.Totp` throw `InvalidOperationException` naming the lifetime.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Authentication.PostgreSql` | Production hosts on PostgreSQL | Tests without a database | Requires `resources provision` before first start |
| `Headless.Authentication.SqlServer` | Production hosts on SQL Server | Tests without a database | Requires `resources provision` before first start |
| `Headless.Authentication.InMemory` | Unit tests and local single-process development | Multi-replica or durable deployments | Process-local; lost on restart |

---

## Headless.Authentication.Abstractions

Contracts for challenges, credential verifiers, sessions, impersonation, JWT/JWKS, claims enrichment, and flow policy, plus localized `AuthenticationErrors` (`auth:*`).

### Setup

```bash
dotnet add package Headless.Authentication.Abstractions
```

Reference this package alone from domain and application projects. Composition roots install `Headless.Authentication` and the chosen provider packages.

**Verify:** application projects compile against `IChallengeService`, `ICredentialVerifier<T>`, `ISessionManager`, `IImpersonationManager`, and `IAuthenticationFlowEvaluator` without referencing any storage or ASP.NET Core package.

---

## Headless.Authentication

Core engine, setup builder, built-in `OtpCredentialVerifier` and `MagicLinkCredentialVerifier`, `JwtAccessTokenIssuer`, `DefaultJwksProvider`, `AuthenticationFlowEvaluator`, and shared relational SQL store.

### Setup

```bash
dotnet add package Headless.Authentication
```

Full self-issuing setup:

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddChallenges(c =>
    {
        c.Pepper = builder.Configuration["Auth:ChallengePepper"]!;
        c.DefaultTimeToLive = TimeSpan.FromMinutes(10);
        c.DefaultMaxAttempts = 5;
    });
    auth.AddSessions(s =>
    {
        s.Pepper = builder.Configuration["Auth:SessionPepper"]!;
        s.GraceWindow = TimeSpan.FromSeconds(15);
        s.GracePolicy = SessionGracePolicy.Reissue;
    });
    auth.AddJwtTokens(j =>
    {
        j.Issuer = "https://auth.example.com";
        j.Audiences = ["api"];
        j.AddRsaPemKey("rsa-2026", builder.Configuration["Auth:RsaPrivateKeyPem"]!);
    });
    auth.AddFlowPolicy(f => f.RolesRequiringMfa = ["admin"]);
    auth.AddRefreshValidator<AppSessionRefreshValidator>();
    auth.AddClaimsEnricher<AppClaimsEnricher>();
});
```

**Verify:** host startup passes option validation (missing/short peppers, invalid key/algorithm pairs, or missing active signing key fail start loudly), and calling `ISessionManager.IssueAsync` followed by `RefreshAsync` advances `Session.Generation` from `1` to `2`.

### Configuration

`AddChallenges()`, `AddSessions()`, `AddJwtTokens()`, and `AddFlowPolicy()` enable a capability without configuring it in place. Use them when `services.Configure<TOptions>(...)` or a post-configure class sets the options. Required values, such as a pepper or the JWT issuer, must still come from there, or startup fails.

- **`ChallengeOptions`**: `DefaultTimeToLive` (10m, min 1µs), `DefaultMaxAttempts` (5), `DefaultNumericCodeLength` (6), `DefaultOpaqueTokenByteLength` (32), `ConsumedRetention` (0s, max `36,500` days), `Retention` (`RetentionBatchOptions`: `BatchSize` 500, `MaxBatchesPerRun` 20, `MaxRunDuration` 30s), `ActiveKeyId` (`"v1"`), `Pepper` (required, >= 32 chars), `PreviousPeppers`.
- **`SessionOptions`**: `StandardIdleLifetime` (7d, min 1µs), `StandardAbsoluteLifetime` (30d), `PersistentIdleLifetime` (30d, min 1µs), `PersistentAbsoluteLifetime` (90d), `ShortLivedIdleLifetime` (1h, min 1µs), `ShortLivedAbsoluteLifetime` (8h), `DefaultImpersonationLifetime` (1h, min 1µs), `MaxImpersonationLifetime` (4h), `AccountTypeLifetimes`, `GraceWindow` (15s, `0` or 1µs–5m), `GracePolicy` (`Reissue`), `RevokedRetention` (7d, max `36,500` days), `Retention` (`RetentionBatchOptions`: `BatchSize` 500, `MaxBatchesPerRun` 20, `MaxRunDuration` 30s), `ActiveKeyId` (`"v1"`), `Pepper` (required, >= 32 chars), `PreviousPeppers`.
- **`JwtTokenOptions`**: `Issuer` (required), `Audiences` (at least one), `TokenType` (`"at+jwt"`), `AccessTokenLifetime` (15m), `ImpersonationAccessTokenLifetime` (10m), `AccountTypeAccessTokenLifetimes`, `ClockSkew` (1m), `EmitNotBefore` (`null` emits `nbf` when `ClockSkew > 0`), `SigningKeys` (exactly one active key, which needs its private part; an inactive key may hold only the public part; every key is validated for algorithm compatibility and cryptographic strength).
- **`TotpOptions`**: `Issuer` (`"Headless"`), `SetupLifetime` (15m, min 1µs), `AllowedDriftSteps` (`1`, ±30s), `RecoveryCodeCount` (`10`), `RecoveryCodeLength` (`16`, 80 bits), `RecoveryCodeGroupLength` (`4`), `EncryptionPurpose` (`"Headless.Authentication.TotpSecret"`), `EncryptionScope` (`FieldContext.HostScope`).
- **`SignInFlowPolicyOptions`**: `RolesRequiringMfa`, `AccountTypesRequiringMfa`, `RoleMfaAssuranceLevel` (`Aal2`), `DefaultStepUpMaxAge` (positive when set).

### Design and runtime behavior

- `IClaimsEnricher` implementations run on initial issuance, refresh (`ClaimsEnrichmentContext.IsRefresh`), step-up, and scope updates. Enrichers cannot overwrite reserved framework claims (`sub`, `sid`, `jti`, `iss`, `aud`, `iat`, `nbf`, `exp`, `act`, `amr`, `acr`, `auth_time`).
- `JwtAccessTokenIssuer` emits `account_id` (`UserClaimTypes.AccountId`) whenever `SessionRecord.AccountId` or `VerifiedSubject.AccountId` is set, never emits `SecurityStamp`, and automatically includes `amr: "mfa"` whenever the session's computed assurance level is `Aal2` or higher.
- Access token `exp` is clamped so an access token never outlives the session's remaining absolute lifetime (aligned from the store clock to `TimeProvider` for relational stores), and issuance throws if the session has already expired.
- `IChallengeService.IssueAsync` and `ISessionManager.IssueAsync` validate key fields with `Argument.IsPortableKey` (rejecting surrounding whitespace, NUL, and unpaired UTF-16 surrogates) before touching any provider.
- **Retention targets and bounded purging:** `AddSessions` registers the enabled `IRetentionTarget` named `authentication.sessions` and `AddChallenges` registers `authentication.challenges`; both are backed by the scoped `IAuthenticationRetentionPurger`, which drains `ISessionManager.PurgeExpiredAsync` and `IChallengeService.PurgeExpiredAsync` using `SessionOptions.Retention` and `ChallengeOptions.Retention`. On PostgreSQL and SQL Server, each purge arm runs as an index-seeking batch delete (`IdleExpiresAt`, `AbsoluteExpiresAt`, `RevokedAt` for sessions; `ExpiresAt`, `ConsumedAt`, `RevokedAt` for challenges) that preserves active rows, live TOTP replay markers, and revoked/consumed rows inside their configured grace windows. Run automatically via `headless.retention` when `Headless.Jobs` is installed, or via `retention run --target authentication.sessions` / `authentication.challenges`.

---

## Headless.Authentication.InMemory

Bounded, thread-safe in-memory challenge and session stores driven by the registered `TimeProvider`.

### Setup

```bash
dotnet add package Headless.Authentication.InMemory
```

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UseInMemory(options =>
    {
        options.MaxChallenges = 50_000;
        options.MaxSessions = 50_000;
    });
    auth.AddChallenges(c => c.Pepper = "dev-challenge-pepper-at-least-32-characters-long");
});
```

**Verify:** tests advancing `FakeTimeProvider` past `DefaultTimeToLive` observe `ChallengeVerifyFailureReason.Expired`.

A host outside `Development` and `Test` that registers `UseInMemory()` fails to start until you allow the `Authentication.InMemory` [development-only rule](utilities.md#development-only-rules). Set a test host's environment to `Development` or `Test`.

---

## Headless.Authentication.PostgreSql

PostgreSQL storage for `authentication_challenges`, `authentication_sessions`, `authentication_authenticators`, and `authentication_recovery_codes` in the `headless` schema.

### Setup

```bash
dotnet add package Headless.Authentication.PostgreSql
```

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddChallenges(c => c.Pepper = challengePepper);
    auth.AddSessions(s => s.Pepper = sessionPepper);
    auth.AddJwtTokens(j =>
    {
        j.Issuer = "https://auth.example.com";
        j.Audiences = ["api"];
        j.AddRsaPemKey("rsa-2026", rsaPrivateKeyPem);
    });
});
```

Overloads: `UsePostgreSql()`, `UsePostgreSql(string connectionString)`, `UsePostgreSql(IConfiguration)`, `UsePostgreSql(Action<PostgreSqlAuthenticationOptions>)`, `UsePostgreSql(Action<PostgreSqlAuthenticationOptions, IServiceProvider>)`.

`PostgreSqlAuthenticationOptions` exposes `ConnectionString` (required unless `DataSource` is set), `DataSource` (caller-owned `NpgsqlDataSource?`, takes precedence over `ConnectionString`, inherited automatically by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source), and `CommandTimeout` (default 30 seconds).

PostgreSQL truncates identifiers longer than 63 bytes, so every relational provider refuses a custom table name whose longest derived constraint or index name would exceed that: at most 44 characters for `ChallengesTableName`, 40 for `SessionsTableName`, 60 for `AuthenticatorsTableName`, and 46 for `RecoveryCodesTableName`. When multiple table names are customized together, their combined `Authentication:<challenges>:<sessions>:<authenticators>:<recoveryCodes>` schema history feature identifier must also stay within 200 characters (at most 182 characters across all four custom names).

**Verify:** run `dotnet MyApp.dll resources provision`, then `dotnet MyApp.dll resources verify -k Schema` and confirm `Authentication` reports `Ok`.

---

## Headless.Authentication.SqlServer

SQL Server storage for `AuthenticationChallenges`, `AuthenticationSessions`, `AuthenticationAuthenticators`, and `AuthenticationRecoveryCodes` in the `headless` schema.

### Setup

```bash
dotnet add package Headless.Authentication.SqlServer
```

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UseSqlServer();
    auth.AddChallenges(c => c.Pepper = challengePepper);
    auth.AddSessions(s => s.Pepper = sessionPepper);
    auth.AddJwtTokens(j =>
    {
        j.Issuer = "https://auth.example.com";
        j.Audiences = ["api"];
        j.AddRsaPemKey("rsa-2026", rsaPrivateKeyPem);
    });
});
```

Overloads: `UseSqlServer()`, `UseSqlServer(string connectionString)`, `UseSqlServer(IConfiguration)`, `UseSqlServer(Action<SqlServerAuthenticationOptions>)`, `UseSqlServer(Action<SqlServerAuthenticationOptions, IServiceProvider>)`.

To keep custom table names portable across providers, `SqlServerAuthenticationOptions` enforces the same derived-identifier bounds as PostgreSQL: at most 44 characters for `ChallengesTableName`, 40 for `SessionsTableName`, 60 for `AuthenticatorsTableName`, and 46 for `RecoveryCodesTableName`, and at most 200 characters for the combined `headless_schema_history` feature identifier when multiple names are customized together.

**Verify:** run `dotnet MyApp.dll resources provision`, then `dotnet MyApp.dll resources verify -k Schema` and confirm `Authentication` reports `Ok`.

---

## Headless.Authentication.Identity

ASP.NET Core Identity credential verifiers: `ICredentialVerifier<PasswordCredential>`, `ICredentialVerifier<TotpCredential>` (with atomic replay protection), and `ICredentialVerifier<PasskeyCredential>` (WebAuthn assertions).

### Setup

```bash
dotnet add package Headless.Authentication.Identity
```

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.AddIdentityVerifiers<AppUser>(options =>
    {
        options.LockoutOnPasswordFailure = true;
        options.EnableTotpReplayProtection = true;
        options.TotpReplayWindow = TimeSpan.FromSeconds(150);
    });
});
```

**Verify:** calling `ICredentialVerifier<TotpCredential>.VerifyAsync` twice with the same valid TOTP code inside `TotpReplayWindow` (default 150 seconds, matching Identity's ±2 step acceptance window) succeeds once and returns `CredentialVerificationFailureReason.ReplayDetected` on the second call, while non-digit variants such as a leading `+` are refused before Identity sees them and count as wrong codes.

### Design and runtime behavior

- `IdentityPasswordCredentialVerifier<TUser>` supports both `Identifier` (trimmed) and direct `SubjectId` lookup (for step-up re-authentication), runs a cached decoy hash verification when a user is missing or has no password, and verifies the password before reporting `LockedOut` or `NotAllowed` so wrong passwords never act as a user-existence or lockout oracle. A correct password clears `AccessFailedCount` only when the account has no second factor. With one, the count stays until the second factor succeeds or the account locks out, so a caller who knows the password cannot reset it between guesses at the code.
- Replace `IIdentityUserLookup<TUser>` or `IIdentitySubjectMapper<TUser>` in DI to customize identifier resolution (e.g., phone/national-id lookup) or custom subject fields (`AccountType`, `AccountId`, `TenantId`). For multi-user-type hosts, call `AddIdentityVerifiers<TUser>(realm)` to register keyed verifiers under `realm`.
- When an `IChallengeStore` is registered, Headless automatically wires an atomic primary-key-based `ChallengeStoreTotpReplayGuard` suitable for multi-replica hosts (canonicalizing numeric TOTP codes and resolved user IDs); otherwise it falls back to a bounded in-memory guard. Register a custom `ITotpReplayGuard` before `AddHeadlessAuthentication` to override it (e.g., with Redis).
- When you want encrypted-at-rest TOTP secrets, monotonic step enforcement, and single-use recovery codes instead of ASP.NET Core Identity's plaintext `AspNetUserTokens` authenticator key, enable `auth.AddTotp()` alongside `auth.AddIdentityVerifiers<TUser>()` (default or named realm, in either registration order); Headless automatically wraps encrypted TOTP and recovery-code verification with Identity eligibility, lockout accounting, and `IIdentitySubjectMapper<TUser>` mapping. Resolving `ICredentialVerifier<RecoveryCodeCredential>` without `AddTotp()` throws `InvalidOperationException`.
- `IdentityTotpCredentialVerifier<TUser>` emits a single `Possession` proof (`totp`, `Aal1`); combining it with a knowledge or inherence factor on the session elevates the session to `Aal2` and emits `amr: "mfa"`.
- `IdentityPasskeyCredentialVerifier<TUser>` persists the updated `SignCount` through `UserManager.AddOrUpdatePasskeyAsync`, maps user-verified passkeys (`IsUserVerified = true`) to `AssuranceLevel.Aal2` (`MultiFactor`), maps non-user-verified passkeys to `AssuranceLevel.Aal1` (`Possession`), and tags `hwk`/`swk` as `Metadata`.

---

## Headless.Authentication.AspNetCore

JWT bearer setup with live key-rotation support, RFC 9068 `at+jwt` + per-key algorithm enforcement, automatic impersonation liveness checks and opt-in session liveness checks, path-prefix-scoped query-string JWT transport (for SignalR/WebSockets/SSE), `application/jwk-set+json` JWKS endpoint mapping, `IRefreshTokenCookie` (`__Host-` `HttpOnly` + `Secure`), `ClaimsPrincipal` helpers, and MVC and Minimal API step-up, non-impersonation, and same-origin CSRF gates.

### Setup

```bash
dotnet add package Headless.Authentication.AspNetCore
```

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddSessions(s => s.Pepper = sessionPepper);
    auth.AddJwtTokens(j =>
    {
        j.Issuer = "https://auth.example.com";
        j.Audiences = ["api"];
        j.AddRsaPemKey("rsa-2026", rsaPrivateKeyPem);
    });
    auth.AddAspNetCore(options =>
    {
        options.ValidateImpersonationLiveness = true;
        options.ValidateSessionLivenessOnAllRequests = false;
        options.WriteTokenExpiredHeader = true;
        options.StepUpValidationMode = StepUpValidationMode.StoreWhenAvailable;
        options.Transport.TokenSources = JwtTokenSources.Header | JwtTokenSources.QueryString;
        options.Transport.QueryPathPrefixes = ["/hubs"];
    });
    auth.AddRefreshTokenCookie();
    auth.AddSameOriginGuard(options =>
    {
        options.AllowedOrigins = ["https://app.example.com"];
    });
});

builder.Services
    .AddAuthentication(AuthenticationConstants.Schemes.Bearer)
    .AddHeadlessJwtBearer();
```

Map JWKS and gate endpoints:

```csharp
app.MapHeadlessJwks();

app.MapPost("/auth/refresh", refreshHandler).RequireSameOrigin();

app.MapPost("/admin/payouts", handler)
    .RequireStepUp(
        AssuranceLevel.Aal2,
        maxAge: TimeSpan.FromMinutes(5),
        requiredMethods: [AuthenticationMethodNames.Totp]
    )
    .RequireNonImpersonatedSession();
```

Which policy applies beside the two conventions:

- **The endpoint names no policy:** the app's `DefaultPolicy`, so a requirement in it, such as a `TenantRequirement`, still holds.
- **The endpoint names one,** with `RequireAuthorization("StaffOnly")` or `RequireAuthorization(policy => ...)`: that policy alone. Put a `TenantRequirement` in it when the endpoint needs a tenant.
- **`FallbackPolicy` never applies,** because the endpoint has authorization data of its own. The attributes below add none, so on an action without `[Authorize]` the fallback policy applies and `DefaultPolicy` does not.

On MVC controllers or actions:

```csharp
[HttpPost("refresh")]
[RequireSameOrigin]
public IActionResult Refresh() => Ok();

[HttpPost("payouts")]
[RequiresStepUp(
    MinimumAssurance = AssuranceLevel.Aal2,
    MaxAgeSeconds = 300,
    RequiredMethods = [AuthenticationMethodNames.Totp]
)]
[DisallowImpersonation]
public IActionResult CreatePayout() => Ok();
```

- **Browser refresh-token cookie (`IRefreshTokenCookie`):** writes, reads, and deletes a hardened cookie (`HttpOnly = true`, `Secure = true`, `IsEssential = true`, `SameSite = Strict` or `Lax`; `SameSiteMode.None` is rejected). Defaults to `__Host-headless_session` with `Path = "/"` and `Domain = null`, and validates `__Host-` invariants at startup. See [refresh-token cookies](#refresh-token-cookies) for browser-session cookies and one cookie per realm.
- **Same-origin CSRF guard (`[RequireSameOrigin]` / `.RequireSameOrigin()`):** evaluates `Origin` and `Sec-Fetch-Site` and fails closed with HTTP 403 ProblemDetails (`auth:cross_site_request`, using `IProblemDetailsCreator` when registered). Accepts exact self-origin (`same-origin`) or listed `AllowedOrigins` / `IsOriginAllowed` (`same-site` or absent `Sec-Fetch-Site`), rejects `cross-site`, `none`, repeated headers, and missing or blank `RequiredHeaderName`.
- **Path-scoped query-string JWT transport (`JwtTransportOptions`):** defaults to `JwtTokenSources.Header`. When `JwtTokenSources.QueryString` is enabled, `QueryPathPrefixes` (such as `["/hubs"]`) is required so tokens in URLs are never accepted on ordinary API routes.
- `AddAspNetCore()` registers authorization handlers (`StepUpAuthorizationHandler` and `DisallowImpersonationAuthorizationHandler`) and default `SameOriginOptions`, and can be used standalone on OIDC resource servers without `AddJwtTokens()`. `AddHeadlessJwtBearer(...)` wires Headless `JwtBearerOptions` exclusively for schemes registered through it. Both handlers and the `ClaimsPrincipal` helpers (`TryGetSessionId`, `IsImpersonating`, `GetActorClaim`) read claims exclusively from authenticated identities, preferring the primary authenticated identity and honoring secondary authenticated identities.
- Step-up and impersonation-guard failures attach a typed `StepUpAuthorizationFailureReason` carrying `ErrorCode` (`auth:step_up_required`, `auth:impersonation_not_allowed`, `auth:session_inactive`, `auth:impersonation_inactive`) and optional `EvaluationResult` so custom `IAuthorizationMiddlewareResultHandler` implementations can emit structured problem details.

**Verify:** send an AAL1 access token to a `[RequiresStepUp]` MVC action and a `.RequireStepUp(...)` Minimal API endpoint and confirm both return 403; after `ISessionManager.StepUpAsync` with TOTP, confirm both return 200; start an impersonation session, confirm `[DisallowImpersonation]` returns 403, stop it via `IImpersonationManager.StopAsync`, and confirm the impersonation token immediately returns 401.

### Refresh-token cookies

Register the default cookie and, on a multi-realm host, one cookie per realm. Give each its own `Name`:

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.AddRefreshTokenCookie();
    auth.AddRefreshTokenCookie("admin", options => options.Name = "__Host-admin_session");
});
```

Inject the default cookie as `IRefreshTokenCookie` and a realm's cookie with `[FromKeyedServices]`. For a session Headless issued, pass the session on every write, so the cookie's lifetime follows it:

```csharp
app.MapPost(
        "/admin/auth/refresh",
        async (
            [FromKeyedServices("admin")] IRefreshTokenCookie cookie,
            ISessionManager sessions,
            CancellationToken ct
        ) =>
        {
            if (cookie.Read() is not { } token)
            {
                return Results.Unauthorized();
            }

            var result = await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = token, Realm = "admin" },
                ct
            );

            if (!result.Succeeded)
            {
                return Results.Unauthorized();
            }

            cookie.Write(result.RefreshToken!, result.Session!);

            return Results.Ok(new { accessToken = result.AccessToken!.Token });
        }
    )
    .RequireSameOrigin();
```

- **Lifetime:** `Write(token, session)` follows the session. A `Persistent` session gets a cookie that expires at its `IdleExpiresAt`. A `Standard` or `ShortLived` session gets a cookie with neither `Expires` nor `Max-Age`, which ends with the browser: use it for a sign-in without "remember me". Pass `persistent: true` or `persistent: false` to override that. A persistent write throws `InvalidOperationException` when the session has expired.
- **Clock skew:** pass the `SessionRecord` that sign-in or refresh returned, not its expiry. The PostgreSQL and SQL Server stores stamp `IdleExpiresAt` and `AbsoluteExpiresAt` on the database clock, and `Write` allows for a host `TimeProvider` that differs from it, by NTP drift or a `FakeTimeProvider`. The expiry of a session from a custom `ISessionStore` is compared with the host clock as it is.
- **Sessions you store yourself:** when the app keeps refresh tokens outside `ISessionManager` and has no `SessionRecord`, call `Write(token, expiresAt)`. The cookie expires at that instant, and `Write(token, expiresAt: null)` writes one that ends with the browser. Name the argument when you pass a literal `null`, because `Write(token, null)` is ambiguous between the two overloads and does not compile. The expiry is compared with the host `TimeProvider`, and one that is not in the future throws `InvalidOperationException`. Never pass a `SessionRecord`'s expiry to it: under clock skew it refuses a live session after the sign-in or refresh has already been committed.
- **Rotation:** each write replaces the cookie's lifetime. When you override `persistent` at sign-in, pass the same value in the refresh endpoint, because the first rotation otherwise returns the cookie to the session's own lifetime. With `Write(token, expiresAt)`, keep passing `expiresAt: null` for a sign-in that started without "remember me".
- **Session restore:** a browser that reopens its previous session on startup can also restore a browser-session cookie. Rely on the session's idle and absolute limits, not on the cookie, to end access on a shared computer.
- **Names:** startup fails with `InvalidOperationException` when two registered cookies share a `Name`, compared without case. A different `Path` or `Domain` does not separate them, because a request carries only the cookie's name and value.
- **Realm options:** a realm's cookie starts from the option defaults and never inherits the default cookie's values. Resolving a realm that has no registered cookie fails like any missing keyed service.
- **Same-origin realms:** separate cookies do not isolate realms from each other's scripts. A `Path = "/"` cookie travels to every endpoint on the host, so read each realm's cookie only in that realm's endpoints and pass the matching `Realm` to `ISessionManager`.

**Verify:** sign in to both realms in one browser and confirm two cookies with different names. Refresh one realm and confirm the response's only `Set-Cookie` header names that realm's cookie. Sign in without "remember me" and confirm the header has neither `expires` nor `max-age`.
