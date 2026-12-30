---
domain: API & Web
packages: Api.Identity
---

# ASP.NET Core Identity helpers

> Part of [API & Web](../api.md). Token providers, localized Identity errors, the lookup normalizer, and the `Basic` and `ApiKey` authentication schemes.

## Headless.Api.Identity

ASP.NET Core Identity integration. Apps that do not use ASP.NET Core Identity do not need it.

### API and behavior

- `IdentityBuilder.AddHeadlessLookupNormalizer()`: replaces Identity's upper-invariant `ILookupNormalizer` with `HeadlessLookupNormalizer`, so stored usernames and emails normalize the same way as `Headless.Text.LookupNormalizer`.
- `IdentityBuilder.AddPasswordResetTokenProvider<TUser>()`, `AddPasswordResetCodeProvider<TUser>()`, `AddEmailConfirmationTokenProvider<TUser>()`, and `AddEmailConfirmationCodeProvider<TUser>()`: register the provider and make it Identity's password-reset or email-confirmation provider. The code providers share one RFC 6238 `TotpRfc6238Generator`, register `TimeProvider.System` when no `TimeProvider` is registered, and validate their options at startup (`Name` non-empty, `Timestep` positive, `Variance` in `0..3`, and defined `HashMode`).
- `TotpRfc6238Generator`: `GenerateCode` returns the code for the current time step, `ValidateCode` returns whether a code matches a step in the accepted window, and `FindMatchingTimeStep` returns the newest matching step or `null`. All three reject undefined `TotpHashMode` values and timestamps before the Unix epoch (`1970-01-01T00:00:00Z`), and `ValidateCode`/`FindMatchingTimeStep` require `variance` in `0..3`. None of them records use: [accept each code once](#accept-each-totp-code-once).
- `HeadlessIdentityErrorDescriber`, `IdentityResultExtensions`, and `IdentityErrors` (`Headless.Api.Identity`): localized `auth:` and `user:` errors, grouped as `IdentityErrors.Auth` and `IdentityErrors.User`, with their codes on `IdentityErrors.Codes`. The `params` of an error carry `userName` or `email` for an invalid or taken value, `name` for a role, `minLength` or `uniqueChars` for a password rule, `period` (a time span) and `maxAttempts` (a number) for too many request attempts, and `timeUntilNextRequest` and `timeToCooldown` (time spans) for a cooldown.
- `identityResult.ToResult(passwordField = "password", currentPasswordField = "currentPassword")`: a `Result` to return from an endpoint. Input the caller can correct becomes a `ValidationError`, so the client gets 422 with `errors` by field: a new password that breaks the policy or was used before under `passwordField`, a wrong current password under `currentPasswordField`, and an invalid username, email, or role name under `userName`, `email`, and `role`. Name a field when your request calls it something else: `ToResult(passwordField: "newPassword")`. Every other failure (a taken username or email, an invalid token) is a `ConflictError` with the first error Identity reported: 409 with `error`. When Identity reports both kinds, the answer is the 422. It reads the codes of `HeadlessIdentityErrorDescriber` and of Identity's own `IdentityErrorDescriber`; a plain `IdentityError` your own validator adds under another code is a conflict. An error you add with `ToIdentityError()` keeps its kind: `AccountErrors.PasswordInBreach().ToIdentityError()`, from an entry under `validation`, answers 422. The result has no field for that rule, so it answers under the empty name; name the field with `Error.Validation("password", AccountErrors.PasswordInBreach()).ToIdentityError()`.
- `ConfigureApiApplicationCookie()`: answers the Identity cookie's login and access-denied redirects with 401 and 403 instead of a redirect.
- `AddBasicScheme()` and `AddApiKey()`: register the `Basic` and `ApiKey` schemes. Each handler authenticates only credentials sent for its own scheme. Both also register `DynamicAuthenticationSchemeProvider`, which picks the API-key, Basic, or bearer scheme per request from the credentials it carries, for authenticate, challenge, and forbid, whatever name each scheme was registered under (rules under this section's Runtime behavior). Sign-in and sign-out keep the configured defaults, because none of those schemes can sign in or out.

### Design constraints

- `EmailConfirmationCodeProvider<TUser>` binds each code to the user's email address. For a user whose email is `null` or white space, such as a phone-only account, `ValidateAsync` returns `false`, so `ConfirmEmailAsync` fails with an invalid-token result, and `GenerateAsync` throws `InvalidOperationException`. Check the email before you generate a code.
- Basic authentication validates the password through `SignInManager.CheckPasswordSignInAsync(..., lockoutOnFailure: true)`, so Identity lockout policies apply to failed Basic credentials.
- **Credential cache.** `BasicAuthenticationOptions.CredentialCacheDuration` and `ApiKeyAuthenticationSchemeOptions.CredentialCacheDuration` default to `null` (off). With a positive lifetime of at most one hour, the handler reads the user's version from a shared store on every attempt with a credential that host has cached. A matching local entry skips the credential lookup, the Basic password hash, the sign-in and lockout checks, and the claims and role queries. [Set up credential cache invalidation](../identity.md#invalidate-cached-credentials).
  - A Basic cache hit skips the reset of the user's failed-attempt count, so failures from elsewhere add up toward lockout until the next full check.
  - Only successes are cached. A failed credential always runs the full check, so it still counts toward lockout.
  - Entries expire a fixed time after the request that created them. Hits do not extend them. Each scheme holds at most `CredentialCacheMaxEntries` (default 1000) in a private cache, not the application's `IMemoryCache`. The cache never holds the secret and empties on restart. Each request gets its own copy of the cached principal, so claims a request changes do not reach the next cache hit. Expiry follows the registered `TimeProvider`.
  - Each scheme's cache reports `dotnet.cache.requests` (tag `dotnet.cache.request.result`: `hit` or `miss`), `dotnet.cache.entries`, and `dotnet.cache.evictions` on the `Microsoft.Extensions.Caching.Memory.MemoryCache` meter, with `dotnet.cache.name` set to `Headless.Api.Identity.Credentials.` and the scheme name. `AddHeadless()` subscribes to that meter. Without it, call `AddMeter` with that name. A `hit` means an entry was found. When the user's version has changed since, the request still runs the full check.
- Throw or return the request-limit errors as they are (`IdentityErrors.Auth.RequestForgetPasswordAttemptsExceeded` and `RequestForgetPasswordCooldown`, `IdentityErrors.Auth.RequestVerifyEmailAttemptsExceeded` and `RequestVerifyEmailCooldown`) . Each is a `RateLimitedError` that already holds the time left, so the response is 429 with `Retry-After`. To report one for an attempt budget, build it from the wait the limiter gives: `attempt.ThrowIfRejected(retryAfter => IdentityErrors.Auth.RequestForgetPasswordAttemptsExceeded(retryAfter, attempt.Limit))`.
- The `IdentityErrors` password-reset and email-verification throttling messages format durations with Humanizer in the current UI culture. The package ships `Humanizer.Core.ar`, so any Arabic request, `ar-EG` included, gets Arabic durations. Any other culture gets English unless the application references the matching `Humanizer.Core.<culture>` package.

### Install

```bash
dotnet add package Headless.Api.Identity
```

### Setup and use

```csharp
builder.Services
    .AddIdentityCore<AppUser>()
    .AddHeadlessLookupNormalizer()
    .AddPasswordResetCodeProvider<AppUser>(configureOptions: null)
    .AddEmailConfirmationCodeProvider<AppUser>(configureOptions: null);

builder.Services
    .AddAuthentication(AuthenticationConstants.Schemes.Bearer)
    .AddApiKey<AppUser, Guid, AppApiKeyStore>()
    .AddBasicScheme<AppUser, Guid>();
```

**Verify:** a request with a valid `Authorization: Basic` header reaches an endpoint that requires the `Basic` scheme, and the same endpoint answers 401 to a wrong password. An invalid `CredentialCacheDuration` fails host start.

To skip the full credential check for repeated requests, [configure a shared version store](../identity.md#invalidate-cached-credentials) and set the lifetime on each scheme you want to cache.

```csharp
builder.Services
    .AddAuthentication(AuthenticationConstants.Schemes.Bearer)
    .AddApiKey<AppUser, Guid, AppApiKeyStore>(configureOptions: options =>
        options.CredentialCacheDuration = TimeSpan.FromMinutes(1))
    .AddBasicScheme<AppUser, Guid>(configureOptions: options =>
        options.CredentialCacheDuration = TimeSpan.FromMinutes(1));
```

API keys are read from the configured header. Query-string keys are routed and accepted only when `ApiKeyAuthenticationSchemeOptions.AllowApiKeyInQueryString` is `true`. Both options classes implement `IHttpCredentialSchemeOptions`, so `Headless.OpenApi` publishes each registered scheme: an `apiKey` header scheme named after the scheme, an `apiKey` query scheme (`{scheme}Query`) while the query fallback is on, and an HTTP `basic` scheme for `AddBasicScheme()`.

### Accept each TOTP code once

`ValidateCode` accepts the same code for as long as its step stays in the window. When your application verifies codes with `TotpRfc6238Generator` directly, call `FindMatchingTimeStep` and store the step it returns. For authenticator-app sign-in, use `ITotpService` instead, which already refuses a used step. See [Encrypted TOTP authenticators](../authentication.md#encrypted-totp-authenticators-and-single-use-recovery-codes).

Add a nullable `long` column for the last accepted step, then advance it with one conditional write:

```csharp
var step = generator.FindMatchingTimeStep(secret, code, TimeSpan.FromMinutes(3), variance: 2, modifier);

if (step is null)
{
    return false; // wrong or expired code
}

var updated = await db
    .Users.Where(user => user.Id == userId && (user.LastTotpStep == null || user.LastTotpStep < step))
    .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LastTotpStep, step), cancellationToken);

return updated == 1; // 0 rows: this step or a newer one was already used
```

- Do not read `LastTotpStep`, compare it in code, and then save it. Two concurrent requests with the same code both pass that comparison. The database evaluates the condition in the `UPDATE`, so only one of them changes the row.
- Store the returned step, not one you compute from the clock. The code can match an earlier or a later step than the current one.
- Keep one stored step per secret, modifier, and `timestep`. Steps count from the Unix epoch in units of `timestep`, so reset the stored value when you change the duration.
- `GenerateCode` returns the same code until the step ends. A user who asks for another code in a step they already used gets the refused code again, until the next step starts.

**Verify:** submit one valid code twice. The first call returns `true` and the second returns `false`.

### Runtime behavior

- `AddHeadless()` registers none of these services.
- `AddHeadlessLookupNormalizer()` removes any earlier `ILookupNormalizer` registration, so it wins before or after `AddIdentityCore`.
- `AddApiKey()` and `AddBasicScheme()` set `IdentityOptions.ClaimsIdentity.UserIdClaimType` to `user_id` (`UserClaimTypes.UserId`) and `RoleClaimType` to `role` (`UserClaimTypes.Roles`), so a Basic or API-key principal carries the user ID and roles that `ICurrentUser` reads (idempotency scoping, permission grants, audit actor). They replace only Identity's defaults. A claim type you set explicitly is kept in either order, and then `ICurrentUser` does not see that claim. The setting is global to Identity, so cookie sign-ins through the same `SignInManager` carry the same claim types.
- `AddApiKey()` registers `TApiKeyStore` as a keyed transient under the scheme name (so multiple API-key schemes for the same user type each resolve their own store; no unkeyed `IApiKeyStore<TUser, TUserId>` is registered).
- `AddApiKey()` and `AddBasicScheme()` validate their scheme's options at start: a negative or over-one-hour `CredentialCacheDuration`, a positive one without `AddCredentialCacheInvalidation`, a `CredentialCacheMaxEntries` below 1, an `ApiKeyHeaderName` that is not a valid HTTP token, or a blank `ApiKeyParamName` when `AllowApiKeyInQueryString` is `true`, fails the host. They register `TimeProvider.System` when no `TimeProvider` is registered.
- `AddApiKey()` and `AddBasicScheme()` replace ASP.NET Core's `AuthenticationSchemeProvider` with `DynamicAuthenticationSchemeProvider` and register `IHttpContextAccessor`. A scheme provider you registered yourself is kept, in either order. A host that uses only a bearer scheme keeps ASP.NET Core's provider and selects the scheme through `AddAuthentication(defaultScheme)`.
- `DynamicAuthenticationSchemeProvider` selects a scheme by the handler it was registered with, so a custom name works like the canonical one:
  - An API key in the header (or, when that scheme allows it, the query parameter) of an `AddApiKey()` scheme selects that scheme. Each scheme matches its own `ApiKeyHeaderName` and `ApiKeyParamName`, so `AddApiKey("PartnerKey", configureOptions: o => o.ApiKeyHeaderName = "X-Partner-Key")` beside the default `ApiKey` scheme routes each header to its own scheme. This check runs first.
  - `Authorization: Basic …` selects the `AddBasicScheme()` scheme.
  - Any other `Authorization` header selects the scheme named `Bearer`, or else a scheme registered with ASP.NET Core's `JwtBearerHandler` (`AddJwtBearer("PartnerJwt")`). Another bearer handler is selected only under the name `Bearer`, or through `AddAuthentication(defaultScheme)`.
  - A scheme under a canonical name (`ApiKey`, `Basic`, `Bearer`) is selected whatever its handler.
  - When several schemes of one kind match, the canonical name wins. Without it the provider picks none and the configured default scheme applies.
- The Basic handler's ticket carries the name the scheme was registered under: `AddBasicScheme("partner-basic")` issues `partner-basic` tickets.
