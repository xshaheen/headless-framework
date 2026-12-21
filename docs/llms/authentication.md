---
domain: Authentication
packages: Authentication.Abstractions, Authentication, Authentication.InMemory, Authentication.PostgreSql, Authentication.SqlServer, Authentication.Identity, Authentication.AspNetCore
---

# Authentication

> Sign-in infrastructure for self-issuing and OpenIddict hosts: hashed purpose-bound challenges, credential verifiers, single-row rotating sessions with HMAC counter refresh tokens, RFC 8693 impersonation, JWT/JWKS issuance, flow policy, and MVC and Minimal API step-up gates.

## Orientation

Register the family through `services.AddHeadlessAuthentication(auth => ...)`. Capabilities are opt-in so each host installs only what it owns:

- **Self-issuing API hosts** enable `AddChallenges`, `AddSessions`, `AddJwtTokens`, `AddFlowPolicy`, a durable store (`UsePostgreSql` or `UseSqlServer`), `AddIdentityVerifiers<TUser>` when backed by ASP.NET Core Identity, and `AddAspNetCore` plus `AddHeadlessJwtBearer`.
- **OpenIddict hosts** enable only `AddChallenges`, a store, and verifiers (`AddIdentityVerifiers<TUser>`). Never enable `AddSessions` alongside OpenIddict, because OpenIddict owns refresh-token issuance and rotation.
- **Application code owns all HTTP auth endpoints** (sign-in, refresh, sign-out, OTP send/verify, step-up, impersonation). The framework owns the security invariants and provides an optional `MapHeadlessJwks()` helper.

## Agent Rules

- Feed every credential verifier (`ICredentialVerifier<TCredential>`) into the single `ISessionManager.IssueAsync` path on self-issuing hosts. Never write a verifier that mints sessions or tokens directly.
- Never enable `AddSessions` on an OpenIddict host. Call `IChallengeService` and `ICredentialVerifier<T>` from your OpenIddict custom grant handler instead.
- Do not compare challenge or session expiry against the host clock in application code. The relational stores evaluate expiry, idle deadlines, absolute deadlines, and grace windows on the database clock.
- Leave `TenantId = null` on challenge verification (`VerifyAsync`, `VerifyOpaqueTokenAsync`, `VerifyByTargetAsync`) and session lookups (`GetAsync`, `RefreshAsync`) when sign-in runs before a tenant is ambient. Enter `ICurrentTenant.Change(result.Challenge.TenantId)` before touching tenant-owned EF Core entities so `GuardTenantWrites()` passes.
- Supply high-entropy server peppers (at least 32 characters) for `ChallengeOptions.Pepper` and `SessionOptions.Pepper` from secrets management, never hard-coded in source. Rotate peppers by moving the old pepper into `PreviousPeppers` and bumping `ActiveKeyId`.
- Register asymmetric signing keys (`AddRsaPemKey` or `AddECDsaPemKey`) when external services validate tokens through `IJwksProvider` or `MapHeadlessJwks()`. Symmetric keys (`AddSymmetricKey`) are never exported in JWKS.
- Put `UseAuthentication()` and `UseAuthorization()` after `UseRouting()` when using `[RequiresStepUp]` on MVC controllers/actions or `.RequireStepUp(...)` on Minimal API endpoints.
- Run `resources provision` as a deploy step when using `UsePostgreSql` or `UseSqlServer`. Host startup verifies the tables and does not create them.

## Core Concepts

### Challenges

`IChallengeService` manages OTP codes, magic links, invitations, and contact verification codes in one store. Each challenge secret is hashed with `HMAC-SHA256(pepper, "{challengeId:N}|{purpose}|{secret}")`, bound to a `Purpose`, expires on the store clock, and is single-use. Attempt counting and consumption run in one atomic SQL `UPDATE` statement, so concurrent wrong guesses cannot exceed `MaxAttempts` and concurrent valid submissions produce strictly one winner.

- **Non-consuming preview:** `PeekAsync` and `PeekOpaqueTokenAsync` validate a challenge (including optional `ExpectedTarget`) without incrementing `Attempts` or consuming it (e.g., for invitation preview pages).
- **Revocation vs consumption:** superseded or explicitly revoked challenges (`RevokeByTargetAsync`, `RevokeBySubjectAsync`) stamp `RevokedAt` and return `ChallengeVerifyFailureReason.Revoked`, distinct from `AlreadyConsumed`. Passing `tenantId: null` to `RevokeByTargetAsync` or `RevokeBySubjectAsync` revokes across all tenants.
- **Target binding:** passing `ExpectedTarget` on verification fails with `ChallengeVerifyFailureReason.TargetMismatch` without mutating attempts or consuming the challenge.

### Single-row rotating sessions

Each sign-in creates one row in `authentication_sessions` / `AuthenticationSessions` holding a 32-byte `session_salt`, `key_id`, monotonic `generation` (starting at 1), `rotated_at`, `idle_expires_at`, immutable `absolute_expires_at`, `lifetime_class`, `allow_refresh`, `account_id`, `factor_proofs_json`, `metadata_json`, revocation audit columns (`revocation_detail`, `revoked_by_subject_id`), and optional impersonation binding. Refresh tokens are HMAC-signed counter tokens (`rt1.{sessionId:N}.{generation}.{keyId}.{mac}`), so no per-token child rows grow over time.

- **CAS rotation:** presenting the current generation increments `generation`, stamps `rotated_at` on the database clock, merges `DeviceMetadata` (including `Properties`) and `MetadataUpdates`, and slides `idle_expires_at` clamped to `absolute_expires_at`. `LifetimeClass`, `AbsoluteExpiresAt`, and `FactorProofs` always carry across rotation.
- **Pre-rotation validation & lifecycle hooks:** register `ISessionRefreshValidator` (`auth.AddRefreshValidator<T>()`) to run account/lockout/security-stamp checks after HMAC verification and before committing rotation (failing with `SessionRefreshFailureReason.ValidationRejected` without advancing `generation`, with an option to revoke). Register `ISessionLifecycleHook` (`auth.AddLifecycleHook<T>()`) to observe issuance, rotation, reuse revocation, and explicit revocation.
- **Grace window:** presenting `generation - 1` within `SessionOptions.GraceWindow` follows `SessionOptions.GracePolicy`: `SessionGracePolicy.Reissue` returns the current generation's refresh token and a fresh access JWT without advancing `generation` or extending `rotated_at`; `SessionGracePolicy.Conflict` returns `SessionRefreshFailureReason.ConcurrentRefreshConflict` (map to HTTP 409) without revoking the chain.
- **Reuse detection:** presenting any older generation, or `generation - 1` outside `GraceWindow`, atomically revokes the entire session chain (and cascades `ParentSessionRevoked` to all descendant impersonation sessions up to depth 8), returns `SessionRefreshFailureReason.TokenReuseDetected`, and populates `SessionRefreshResult.Session` for security audit logging.
- **Scope switching & history:** `UpdateScopeAsync` updates `TenantId`, `AccountId`, `AccountType`, and `Metadata` on an active chain while preserving `AbsoluteExpiresAt` and `FactorProofs`. `ListForSubjectAsync` returns paginated active and ended/revoked sessions (`SessionListQuery`), and `PurgeExpiredAsync` respects `SessionOptions.RevokedRetention` for both expired and revoked rows.

### Step-up and factor proof timestamps

Each session records `AuthenticationMethodProof { Method, AssuranceLevel, ProvedAt }` per proved factor and carries those timestamps across every refresh rotation. `IAuthenticationFlowEvaluator`, `[RequiresStepUp]`, and `.RequireStepUp(...)` measure `MaxAge` strictly from when the qualifying factor was last proved, never from session creation or last refresh. Calling `ISessionManager.StepUpAsync` merges newly proved factors onto the active session and optionally issues a fresh access JWT (`MintAccessToken = true` by default) without re-exposing the refresh token; `ReplaceFactorProofsAsync` replaces the proof set when factors are downgraded (e.g., MFA disabled).

### Impersonation and liveness

`IImpersonationManager.StartAsync` returns a typed `ImpersonationStartResult` and creates a `ShortLived` impersonation session bound to the administrator's session chain identifier (`ImpersonatorSessionId`), not to a single refresh generation. By default, impersonation sessions set `AllowRefresh = false` and start with empty `FactorProofs` (`CopyImpersonatorFactorProofs = false`) so impersonation tokens stay short-lived and cannot pass target-user step-up gates unless explicitly opted in. Rotating the administrator's own session keeps active impersonations alive; revoking the administrator's chain (or any ancestor in a multi-hop chain up to depth 8) cascades `ParentSessionRevoked` to every descendant. Issued access tokens carry the standard RFC 8693 `act` claim and support cross-realm issuance via `TargetRealm`.

By default, `AddHeadlessJwtBearer` validates normal access tokens statelessly, automatically calls `ISessionStore.IsActiveAsync` on incoming requests carrying an `act` claim, and provides `HeadlessAuthenticationAspNetCoreOptions.ValidateSessionLivenessOnAllRequests = true` to check `sid` liveness on every request. Use `[DisallowImpersonation]` (MVC) or `.RequireNonImpersonatedSession()` (Minimal API) to block impersonated callers on sensitive endpoints.

### Multi-realm JWT and Identity hosts

Hosts that serve distinct trust domains (e.g., tenant users and platform administrators with separate issuers, signing keys, and Identity user types) can register isolated realms side by side:

- Call `auth.AddJwtRealm("admin", j => ...)` alongside `auth.AddJwtTokens(...)`, pass `Realm = "admin"` on `SessionIssueRequest` / `SessionRefreshRequest` / `SessionStepUpRequest` / `ImpersonationStartRequest.TargetRealm`, wire `.AddHeadlessJwtBearer("AdminBearer", realm: "admin")`, and expose `app.MapHeadlessJwks("/admin/.well-known/jwks.json", realm: "admin")`.
- Call `auth.AddIdentityVerifiers<AdminUser>("admin")` to register keyed `ICredentialVerifier<PasswordCredential>`, `ICredentialVerifier<TotpCredential>`, and `ICredentialVerifier<PasskeyCredential>` resolved via `[FromKeyedServices("admin")]`.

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
    auth.AddClaimsEnricher<AppClaimsEnricher>();
});
```

OpenIddict host setup (challenges and verifiers only; no Headless sessions):

```csharp
builder.Services.AddHeadlessAuthentication(auth =>
{
    auth.UsePostgreSql();
    auth.AddChallenges(c => c.Pepper = builder.Configuration["Auth:ChallengePepper"]!);
    auth.AddIdentityVerifiers<AppUser>();
});
```

**Verify:** host startup passes option validation (missing/short peppers or missing active signing key fail start loudly), and calling `ISessionManager.IssueAsync` followed by `RefreshAsync` advances `Session.Generation` from `1` to `2`.

### Configuration

- **`ChallengeOptions`**: `DefaultTimeToLive` (10m), `DefaultMaxAttempts` (5), `DefaultNumericCodeLength` (6), `DefaultOpaqueTokenByteLength` (32), `ConsumedRetention` (0s), `ActiveKeyId` (`"v1"`), `Pepper` (required, >= 32 chars), `PreviousPeppers`.
- **`SessionOptions`**: `StandardIdleLifetime` (7d), `StandardAbsoluteLifetime` (30d), `PersistentIdleLifetime` (30d), `PersistentAbsoluteLifetime` (90d), `ShortLivedIdleLifetime` (1h), `ShortLivedAbsoluteLifetime` (8h), `DefaultImpersonationLifetime` (1h), `MaxImpersonationLifetime` (4h), `AccountTypeLifetimes`, `GraceWindow` (15s), `GracePolicy` (`Reissue`), `RevokedRetention` (7d), `ActiveKeyId` (`"v1"`), `Pepper` (required, >= 32 chars), `PreviousPeppers`.
- **`JwtTokenOptions`**: `Issuer` (required), `Audiences` (at least one), `AccessTokenLifetime` (15m), `ImpersonationAccessTokenLifetime` (10m), `AccountTypeAccessTokenLifetimes`, `ClockSkew` (1m), `EmitNotBefore` (`null` emits `nbf` when `ClockSkew > 0`), `SigningKeys` (exactly one active key).
- **`SignInFlowPolicyOptions`**: `RolesRequiringMfa`, `AccountTypesRequiringMfa`, `RoleMfaAssuranceLevel` (`Aal2`), `DefaultStepUpMaxAge`.

### Design and runtime behavior

- `IClaimsEnricher` implementations run on initial issuance, refresh (`ClaimsEnrichmentContext.IsRefresh`), step-up, and scope updates. Enrichers cannot overwrite reserved framework claims (`sub`, `sid`, `jti`, `iss`, `aud`, `iat`, `nbf`, `exp`, `act`, `amr`, `acr`, `auth_time`).
- `JwtAccessTokenIssuer` emits `account_id` (`UserClaimTypes.AccountId`) whenever `SessionRecord.AccountId` or `VerifiedSubject.AccountId` is set, and automatically includes `amr: "mfa"` whenever the session's computed assurance level is `Aal2` or higher.
- Access token `exp` is clamped so an access token never outlives `SessionRecord.AbsoluteExpiresAt`.
- `IChallengeService.IssueAsync` and `ISessionManager.IssueAsync` validate key fields with `Argument.IsPortableKey` (rejecting surrounding whitespace, NUL, and unpaired UTF-16 surrogates) before touching any provider.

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

---

## Headless.Authentication.PostgreSql

PostgreSQL storage for `authentication_challenges` and `authentication_sessions` in the `headless` schema.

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
    auth.AddJwtTokens(j => j.AddSymmetricKey("k1", jwtKey));
});
```

Overloads: `UsePostgreSql()`, `UsePostgreSql(string connectionString)`, `UsePostgreSql(IConfiguration)`, `UsePostgreSql(Action<PostgreSqlAuthenticationOptions>)`, `UsePostgreSql(Action<PostgreSqlAuthenticationOptions, IServiceProvider>)`.

**Verify:** run `dotnet MyApp.dll resources provision`, then `dotnet MyApp.dll resources verify -k Schema` and confirm `Authentication` reports `Ok`.

---

## Headless.Authentication.SqlServer

SQL Server storage for `AuthenticationChallenges` and `AuthenticationSessions` in the `headless` schema.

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
    auth.AddJwtTokens(j => j.AddSymmetricKey("k1", jwtKey));
});
```

Overloads: `UseSqlServer()`, `UseSqlServer(string connectionString)`, `UseSqlServer(IConfiguration)`, `UseSqlServer(Action<SqlServerAuthenticationOptions>)`, `UseSqlServer(Action<SqlServerAuthenticationOptions, IServiceProvider>)`.

**Verify:** run `dotnet MyApp.dll resources provision`, then `dotnet MyApp.dll resources verify -k Schema` and confirm `Authentication` reports `Ok`.

---

## Headless.Authentication.Identity

ASP.NET Core Identity credential verifiers: `ICredentialVerifier<PasswordCredential>`, `ICredentialVerifier<TotpCredential>` (with replay protection), and `ICredentialVerifier<PasskeyCredential>` (.NET 10 WebAuthn assertions).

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
        options.TotpReplayWindow = TimeSpan.FromSeconds(90);
    });
});
```

**Verify:** calling `ICredentialVerifier<TotpCredential>.VerifyAsync` twice with the same valid TOTP code inside `TotpReplayWindow` succeeds once and returns `CredentialVerificationFailureReason.ReplayDetected` on the second call.

### Design and runtime behavior

- `IdentityPasswordCredentialVerifier<TUser>` supports both `Identifier` (trimmed) and direct `SubjectId` lookup (for step-up re-authentication), runs a cached decoy hash verification when a user is missing or has no password, and verifies the password before reporting `LockedOut` or `NotAllowed` so wrong passwords never act as a user-existence or lockout oracle.
- Replace `IIdentityUserLookup<TUser>` or `IIdentitySubjectMapper<TUser>` in DI to customize identifier resolution (e.g., phone/national-id lookup) or custom subject fields (`AccountType`, `AccountId`, `TenantId`). For multi-user-type hosts, call `AddIdentityVerifiers<TUser>(realm)` to register keyed verifiers under `realm`.
- When an `IChallengeStore` is registered, Headless automatically wires a durable `IChallengeStore`-backed `ITotpReplayGuard` suitable for multi-replica hosts; otherwise it falls back to a bounded in-memory guard. Register a custom `ITotpReplayGuard` before `AddHeadlessAuthentication` to override it (e.g., with Redis).
- `IdentityPasskeyCredentialVerifier<TUser>` persists the updated `SignCount` through `UserManager.AddOrUpdatePasskeyAsync` after each verified assertion and maps user-verified device-bound hardware keys to `AssuranceLevel.Aal3` and user-verified synced passkeys to `AssuranceLevel.Aal2`.

---

## Headless.Authentication.AspNetCore

JWT bearer setup with automatic impersonation liveness checks and opt-in session liveness checks, JWKS endpoint mapping, `ClaimsPrincipal` helpers, and MVC and Minimal API step-up gates.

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
    });
});

builder.Services
    .AddAuthentication(AuthenticationConstants.Schemas.Bearer)
    .AddHeadlessJwtBearer();
```

Map JWKS and gate endpoints:

```csharp
app.MapHeadlessJwks();

app.MapPost("/admin/payouts", handler)
    .RequireStepUp(
        AssuranceLevel.Aal2,
        maxAge: TimeSpan.FromMinutes(5),
        requiredMethods: [AuthenticationMethodNames.Totp]
    )
    .RequireNonImpersonatedSession();
```

On MVC controllers or actions:

```csharp
[HttpPost("payouts")]
[RequiresStepUp(
    MinimumAssurance = AssuranceLevel.Aal2,
    MaxAgeSeconds = 300,
    RequiredMethods = [AuthenticationMethodNames.Totp]
)]
[DisallowImpersonation]
public IActionResult CreatePayout() => Ok();
```

Step-up and impersonation-guard failures attach a typed `StepUpAuthorizationFailureReason` carrying `ErrorCode` (`auth:step_up_required`, `auth:impersonation_not_allowed`, `auth:session_inactive`, `auth:impersonation_inactive`) and optional `EvaluationResult` so custom `IAuthorizationMiddlewareResultHandler` implementations can emit structured problem details. In stateless claim mode (`StepUpValidationMode.StatelessClaimsOnly` or without `ISessionStore`), a missing or unparseable `auth_time` claim fails closed against any `MaxAge` check.

**Verify:** send an AAL1 access token to a `[RequiresStepUp]` MVC action and a `.RequireStepUp(...)` Minimal API endpoint and confirm both return 403; after `ISessionManager.StepUpAsync` with TOTP, confirm both return 200; start an impersonation session, stop it via `IImpersonationManager.StopAsync`, and confirm the impersonation token immediately returns 401.
