---
domain: Captcha
packages: Captcha.Abstractions, Captcha, Captcha.ReCaptcha, Captcha.Turnstile, Captcha.AspNetCore
---

# Captcha

> Server-side CAPTCHA verification through `ICaptchaVerifier`, with Google reCAPTCHA (v2 and v3) and Cloudflare Turnstile providers, Razor tag helpers for their widgets, and Minimal API and MVC filters that refuse a request before the endpoint runs.

## Orientation

Install `Headless.Captcha.Abstractions` and one or more provider packages. Each provider package brings `Headless.Captcha`, which owns `AddHeadlessCaptcha`.

| Need | Package | Call |
| --- | --- | --- |
| A visible "I'm not a robot" challenge | `Headless.Captcha.ReCaptcha` | `UseReCaptchaV2(...)` |
| An invisible risk score you can act on | `Headless.Captcha.ReCaptcha` | `UseReCaptchaV3(...)`, then inject `IReCaptchaV3Verifier` to read `Score` |
| A privacy-friendly pass or fail, with token re-verification | `Headless.Captcha.Turnstile` | `UseTurnstile(...)` |
| Refuse a request without a valid token before the endpoint binds its body | `Headless.Captcha.AspNetCore` | `RequireCaptcha()` on a Minimal API endpoint or group, `[RequireCaptcha]` on an MVC controller or action |

Register every provider in one `AddHeadlessCaptcha` call: at most one **default** provider, chosen by a `Use*` call on the setup builder, plus any number of **named** providers added with `setup.AddNamed(name, i => i.Use…())`. Inject `ICaptchaVerifier` for the default. Resolve a named provider with `ICaptchaProvider.GetVerifier("name")`.

`ICaptchaVerifier.VerifyAsync(CaptchaVerifyRequest, CancellationToken)` posts the client token to the provider's siteverify endpoint and returns a `CaptchaVerifyResult`.

```csharp
builder.Services.AddHeadlessCaptcha(captcha =>
    captcha
        .UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile"))
        .AddNamed(
            "recaptcha",
            i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3"))
        )
);
```

**Verify:** start the host. A missing `SiteKey` or `SiteSecret`, or an invalid `VerifyBaseUrl`, fails the start with `OptionsValidationException`. Under `RunHeadlessAsync`, `dotnet MyApp.dll check` prints `check failed: ...` and exits 1 for the same mistake. Validation does not prove the secret is right: verify one token from the real widget and assert `result.Success`. A wrong secret makes the verification fail, either as `Success = false` or as a thrown `HttpRequestException`.

## Agent Rules

- Inject `ICaptchaVerifier` for a pass-or-fail check. Inject `IReCaptchaV3Verifier` only to read the v3 `Score`, and `ITurnstileVerifier` only to read `CData` or `Metadata` or to send an `IdempotencyKey`.
- Configure every provider in one `AddHeadlessCaptcha` call. It requires at least one provider (default or named). A second call on the same service collection, zero providers, or a second default throws `InvalidOperationException`. A setup that throws leaves the service collection unchanged.
- Add every provider after the first as a named instance: `setup.AddNamed("name", i => i.Use…(...))`, with exactly one provider per name.
- Do not name a provider with a value that starts with `Headless.Captcha:`. Those names are the reserved `CaptchaConstants` keys, and `CaptchaConstants.IsReservedProviderKey(name)` tests for them. `AddNamed` throws `ArgumentException` for a reserved name and `InvalidOperationException` for a duplicate name.
- Expect `VerifyAsync` to throw when the provider cannot answer: `HttpRequestException` for an unsuccessful siteverify response, and `InvalidOperationException` for a body it cannot read. It does not return a failed result for an outage, unlike `ISmsSender` and `IEmailSender`. Catch the exception and refuse the request, so an outage never lets a request through.
- Check `CaptchaVerifyResult.Success` before you trust the request. On failure, read `ErrorCodes`.
- For reCAPTCHA v3, set `ExpectedAction` to the action the form sends, and set `MinimumScore`. The default `MinimumScore` is `0`, so any scored token passes until you set it. Register one named v3 provider per action when forms send different actions.
- Set `ExpectedHostName` on each provider. Without it, a token solved on another site that uses your site key verifies.
- Render widgets only for the default provider. The tag helpers read the default provider's options and ignore named providers, so make a provider the default when a page renders its widget.
- Register reCAPTCHA through `AddHeadlessCaptcha(c => c.UseReCaptchaV2(...))` or `c.UseReCaptchaV3(...)`. No `AddReCaptchaV2` or `AddReCaptchaV3` method exists on `IServiceCollection`.
- Protect an HTTP endpoint with `Headless.Captcha.AspNetCore`: `.RequireCaptcha()` on a Minimal API endpoint or route group, `[RequireCaptcha]` on an MVC controller or action. Do not call `VerifyAsync` in the handler: the filters run before model binding, refuse an outage with `503`, and verify the token once per request.
- Do not put `[RequireCaptcha]` on a Minimal API handler. It is enforced only on MVC controllers and actions; a Minimal API endpoint needs `.RequireCaptcha()`.
- Behind a proxy or load balancer, call `app.UseForwardedHeaders()` before the endpoints. The filters send `HttpContext.Connection.RemoteIpAddress` as `RemoteIp`, and without it the provider sees the proxy's address.
- Expect the filters to run when the endpoint runs: after authentication, authorization, and the rate limiter. A request the CAPTCHA refuses still counts against a rate limit.
- Use Cloudflare's dummy keys in `TurnstileTestKeys` for development and tests, never in production: `AlwaysPassesSecret` passes validation for `DummyToken`, which any client can obtain from a public dummy sitekey.

---

## Core Concepts

### The pass-or-fail contract

`CaptchaVerifyResult` carries only the fields every provider returns: `Success`, `HostName`, `ChallengeTimestamp`, `Action`, and `ErrorCodes`. Provider-only data lives on derived types behind each provider's own interface:

| Interface | Request | Result adds |
| --- | --- | --- |
| `ICaptchaVerifier` (reCAPTCHA v2, and the base view of every provider) | `CaptchaVerifyRequest` | Nothing |
| `IReCaptchaV3Verifier` | `CaptchaVerifyRequest` | `Score` on `ReCaptchaV3VerifyResult` |
| `ITurnstileVerifier` | `TurnstileVerifyRequest` (adds `IdempotencyKey`) | `CData` and `Metadata` on `TurnstileVerifyResult` |

Code that depends only on `ICaptchaVerifier` works with any provider.

### Default and named providers

- **Default.** A `Use*` call on the setup builder. It resolves unkeyed (`ICaptchaVerifier` and its own interface) and also under its `CaptchaConstants` key (`ReCaptchaV2Provider`, `ReCaptchaV3Provider`, or `TurnstileProvider`). At most one.
- **Named.** Added with `AddNamed`. It is keyed only: resolve it by name.

`ICaptchaProvider` resolves both: a named provider by its name, and the default by its `CaptchaConstants` key.

- `GetVerifier(name)` throws `InvalidOperationException` when nothing is registered under the name, listing the registered names.
- `GetVerifierOrNull(name)` returns `null`.
- `RegisteredNames` lists every named provider plus the default's `CaptchaConstants` key.

Use `ICaptchaProvider` when the provider is chosen at run time, for example from a request field. When the provider is fixed and is the default, inject the verifier directly.

`ICaptchaProvider` returns only `ICaptchaVerifier`. To read provider-only data from a named provider, inject its keyed interface: `[FromKeyedServices("login")] IReCaptchaV3Verifier` for `Score`, or `[FromKeyedServices("contact")] ITurnstileVerifier` for `CData`. Every provider is a singleton.

Each provider's `HttpClient` is named by its registration key: the `CaptchaConstants` key for the default, or the instance name for a named provider. To add a proxy or a handler, configure that client: `services.AddHttpClient(CaptchaConstants.TurnstileProvider).ConfigurePrimaryHttpMessageHandler(...)`.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| reCAPTCHA v2 | You want a visible checkbox or image challenge the user solves. | You need an invisible flow or a risk score. | User friction, but a clear human-solved signal. Pass or fail only. |
| reCAPTCHA v3 | You want an invisible score and your own policy on it, such as asking for a second factor between two thresholds. | You need a hard challenge with no policy, or cannot depend on Google. | No friction. `Score` is reCAPTCHA-only; Turnstile and v2 have no equivalent. |
| Turnstile | You want a privacy-friendly, mostly invisible check, with safe re-verification and `cdata`. | You need a numeric score. | No score: the verdict is the policy. |

reCAPTCHA v2 and v3 ship in the same `Headless.Captcha.ReCaptcha` package. They share `ReCaptchaOptions` but register under separate keys and have separate tag helpers.

---

## Headless.Captcha.Abstractions

The provider-agnostic contracts: `ICaptchaVerifier`, the request and result types, `ICaptchaProvider`, and `CaptchaConstants`.

### Setup

```bash
dotnet add package Headless.Captcha.Abstractions
```

```csharp
using Headless.Captcha;

// Verify a token through the default provider.
public sealed class SignupService(ICaptchaVerifier verifier)
{
    public async Task<bool> IsHumanAsync(string token, string? remoteIp, CancellationToken ct)
    {
        var result = await verifier.VerifyAsync(new CaptchaVerifyRequest { Response = token, RemoteIp = remoteIp }, ct);

        return result.Success;
    }
}

// Resolve a provider chosen at run time.
public sealed class MultiProviderService(ICaptchaProvider captchaProvider)
{
    public async Task<bool> IsHumanAsync(string providerName, string token, CancellationToken ct)
    {
        // The name comes from the request, so use the non-throwing lookup.
        var verifier = captchaProvider.GetVerifierOrNull(providerName);

        if (verifier is null)
        {
            return false;
        }

        var result = await verifier.VerifyAsync(new CaptchaVerifyRequest { Response = token }, ct);

        return result.Success;
    }
}
```

**Verify:** in a test, substitute `ICaptchaVerifier` and assert that your code rejects a result with `Success = false` and that it refuses the request when `VerifyAsync` throws `HttpRequestException`.

### Design and runtime behavior

- `ICaptchaVerifier.VerifyAsync(CaptchaVerifyRequest request, CancellationToken cancellationToken = default)` returns `Task<CaptchaVerifyResult>`.
- `CaptchaVerifyRequest` has `required string Response` (the client token) and an optional `string? RemoteIp`.
- `CaptchaVerifyResult` has `bool Success`, `DateTimeOffset? ChallengeTimestamp`, `string? HostName`, `string? Action`, and `IReadOnlyList<string>? ErrorCodes`.
- `CaptchaConstants` holds the reserved keys: `ReCaptchaV2Provider` (`"Headless.Captcha:ReCaptchaV2"`), `ReCaptchaV3Provider` (`"Headless.Captcha:ReCaptchaV3"`), `TurnstileProvider` (`"Headless.Captcha:Turnstile"`), and `IsReservedProviderKey(name)`.
- `ICaptchaLanguageCodeProvider` supplies the widget language. The default implementation uses the current UI culture. Register your own to override it.

---

## Headless.Captcha

The registration entry point, `AddHeadlessCaptcha`. Each provider package references it.

### Setup

```bash
dotnet add package Headless.Captcha
```

```csharp
using Headless.Captcha;

builder.Services.AddHeadlessCaptcha(captcha =>
{
    // Default: at most one.
    captcha.UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile"));

    // Named, keyed "recaptcha": one provider per AddNamed call.
    captcha.AddNamed("recaptcha", i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3")));
});

var verifier = provider.GetRequiredService<ICaptchaProvider>().GetVerifier("recaptcha");
```

**Verify:** a registration mistake throws from `AddHeadlessCaptcha`, before the host builds. In a test, assert that `ICaptchaProvider.RegisteredNames` contains each named provider and the default's `CaptchaConstants` key.

### Design and runtime behavior

- `AddHeadlessCaptcha(Action<HeadlessCaptchaSetupBuilder>)` registers `ICaptchaProvider`, then the default provider (unkeyed and under its `CaptchaConstants` key), then each named provider.
- `HeadlessCaptchaSetupBuilder` carries no shared options. Each provider binds its own options in its `Use*` call.
- The default `ICaptchaLanguageCodeProvider`, `CultureInfoCaptchaLanguageCodeProvider`, ships here. Providers register it as transient only when no other implementation is registered.

---

## Headless.Captcha.ReCaptcha

Google reCAPTCHA v2 (visible challenge) and v3 (invisible score) verification, plus Razor tag helpers.

### Setup

```bash
dotnet add package Headless.Captcha.ReCaptcha
```

`UseReCaptchaV2` and `UseReCaptchaV3` each have a parameterless overload that binds `Headless:Captcha:ReCaptcha` (`ReCaptchaOptions.SectionPath`) for the default verifier and `Headless:Captcha:ReCaptcha:{name}` in isolation for named instances, plus `IConfiguration`, `Action<ReCaptchaOptions>`, and `Action<ReCaptchaOptions, IServiceProvider>` overloads. `Headless.Captcha.ReCaptcha` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

```csharp
using Headless.Captcha;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessCaptcha(captcha =>
    captcha.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3"))
);

// Read the v3 score by injecting the provider's interface.
public sealed class LoginService(IReCaptchaV3Verifier verifier)
{
    public async Task<bool> IsLikelyHumanAsync(string token, CancellationToken ct)
    {
        var result = await verifier.VerifyAsync(new CaptchaVerifyRequest { Response = token }, ct);

        // Success already includes MinimumScore, ExpectedAction, and ExpectedHostName.
        // Read Score only for a finer policy, such as asking for a second factor below 0.7.
        return result.Success;
    }
}
```

Razor tag helpers render the default provider's widget and script:

```html
<!-- reCAPTCHA v3 -->
<recaptcha-script-v3 hide-badge="true" />
<recaptcha-script-v3-js action="login" callback="onRecaptchaVerified" />

<!-- reCAPTCHA v2 -->
<recaptcha-script-v2 />
<recaptcha-div-v2 />
```

**Verify:** start the host; invalid options fail the start with `OptionsValidationException`. Then verify a token from the rendered widget and assert `result.Success`. For v3, log `Score` on real traffic before you raise `MinimumScore`.

### Configuration

```csharp
options.VerifyBaseUrl = "https://www.google.com/"; // default
options.SiteKey = "your-site-key"; // required; rendered into the widget
options.SiteSecret = "your-secret-key"; // required; used for server-side verification
options.MinimumScore = 0.5f; // v3 only; 0.0 to 1.0 (default 0: no threshold)
options.ExpectedAction = "login"; // v3 only (default null: not checked)
options.ExpectedHostName = "example.com"; // v2 and v3 (default null: not checked)
```

- `SiteKey` and `SiteSecret` must not be empty.
- `MinimumScore` must be between 0 and 1.
- `ExpectedAction` and `ExpectedHostName` must be `null` or non-blank.
- `VerifyBaseUrl` must be HTTPS, or HTTP on loopback for a test server, with no user info.

### Design and runtime behavior

- **Verdict.** `Success` is the full verdict, not Google's raw `success` flag. Google's flag says only that the token is valid for the site key: a bot gets a valid v3 token with a low score, and a token minted for one page's action verifies on any other. A v3 result passes only with a score of at least `MinimumScore`. A v3 response with no score fails, even when `MinimumScore` is `0`. When set, the action must equal `ExpectedAction` (case-sensitive), and the host name must equal `ExpectedHostName` (ignoring case). v2 checks only the host name.
- **Error codes.** A failed check sets `Success = false` and adds `score-too-low`, `action-mismatch`, or `hostname-mismatch` to `ErrorCodes`. `result.ToReCaptchaErrors()` parses `ErrorCodes` into `ReCaptchaError` values, including `ScoreTooLow`, `ActionMismatch`, and `HostNameMismatch`.
- **Score.** `ReCaptchaV3VerifyResult.Score` is between 0.0 and 1.0 when Google returns one, otherwise `0`. It is reported even when the score check fails.
- **No retry or redirects.** The siteverify POST is never retried, because a token is single-use and a replay fails. A host-wide resilience handler, such as `AddHeadless()` service defaults, is removed from this client so it cannot retry either. Automatic HTTP redirects are disabled on the primary handler so redirects cannot leak the site secret or turn POST into GET.
- **HTTP failure.** Before `VerifyAsync` throws for an unsuccessful response, it logs a warning with the status code. The response body is logged only when `IHostEnvironment.IsDevelopment()` is true, because it can echo request detail. A host with no environment counts as Production.
- **Language.** The script URL gets `?hl=` from `ICaptchaLanguageCodeProvider`.
- **Tag helpers.** `<recaptcha-script-v2>`, `<recaptcha-div-v2>`, the `recaptcha-v2-*` attributes on any element (`recaptcha-v2-theme`, `recaptcha-v2-size`, `recaptcha-v2-badge`, `recaptcha-v2-tab-index`, `recaptcha-v2-callback`, `recaptcha-v2-expired-callback`, `recaptcha-v2-error-callback`), `<recaptcha-script-v3>`, and `<recaptcha-script-v3-js>`. `<recaptcha-script-v3-js>` requires a valid JavaScript identifier `callback` when `execute` is `true` (the default) and throws `InvalidOperationException` otherwise. Widget tag helpers merge `g-recaptcha` into any existing `class` attribute.

---

## Headless.Captcha.Turnstile

Cloudflare Turnstile verification, with `idempotency_key` and `cdata`, plus Razor tag helpers.

### Setup

```bash
dotnet add package Headless.Captcha.Turnstile
```

`UseTurnstile` has a parameterless overload that binds `Headless:Captcha:Turnstile` (`TurnstileOptions.SectionPath`) for the default verifier and `Headless:Captcha:Turnstile:{name}` in isolation for named instances, plus `IConfiguration`, `Action<TurnstileOptions>`, and `Action<TurnstileOptions, IServiceProvider>` overloads. `Headless.Captcha.Turnstile` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

```csharp
using Headless.Captcha;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessCaptcha(captcha =>
    captcha
        .UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile"))
        .AddNamed(
            "recaptcha",
            i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3"))
        )
);

// Read Turnstile-only data by injecting the provider's interface.
public sealed class ContactFormService(ITurnstileVerifier verifier)
{
    public async Task<bool> IsHumanAsync(string token, string? remoteIp, CancellationToken ct)
    {
        var result = await verifier.VerifyAsync(
            new TurnstileVerifyRequest
            {
                Response = token,
                RemoteIp = remoteIp,
                IdempotencyKey = Guid.NewGuid().ToString(),
            },
            ct
        );

        return result.Success; // result.CData and result.Metadata when present
    }
}
```

With a second provider, make one the default and name the rest:

```csharp
builder.Services.AddHeadlessCaptcha(captcha =>
    captcha
        .UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile")) // default
        .AddNamed(
            "recaptcha",
            i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3"))
        )
);
```

Razor tag helpers render the default Turnstile provider's widget and script:

```html
<turnstile-script explicit-render="false" />
<turnstile-widget theme="auto" action="login" />
```

**Verify:** start the host; invalid options fail the start with `OptionsValidationException`. Then verify a token from the rendered widget and assert `result.Success`.

### Configuration

```csharp
options.VerifyBaseUrl = "https://challenges.cloudflare.com/"; // default; also the client script base
options.SiteKey = "your-site-key"; // required; rendered into the widget
options.SiteSecret = "your-secret-key"; // required; used for server-side verification
options.ExpectedAction = "login"; // default null: not checked
options.ExpectedHostName = "example.com"; // default null: not checked
```

- `SiteKey` and `SiteSecret` must not be empty.
- `ExpectedAction` and `ExpectedHostName` must be `null` or non-blank.
- `VerifyBaseUrl` must be non-empty HTTPS, or HTTP on loopback for a test server, with no user info. It sets both the siteverify endpoint and the `<turnstile-script>` URL, so a test stub needs one setting.

### Design and runtime behavior

- **Verdict.** When set, the token's action must equal `ExpectedAction` (case-sensitive) and its host name must equal `ExpectedHostName` (ignoring case). A mismatch returns `Success = false` with `action-mismatch` or `hostname-mismatch` in `ErrorCodes`. Unset, the verdict says only that the token is valid for the site key.
- **No score.** `TurnstileVerifyResult` adds `CData` (the `cdata` the widget echoed) and `Metadata` (the Enterprise `metadata` object as a `JsonElement?`), but no score.
- **Re-verification.** Set `TurnstileVerifyRequest.IdempotencyKey` to verify the same token again without a duplicate-token error, for example on a retried request. Through the base `ICaptchaVerifier`, the key is sent only when the request object is a `TurnstileVerifyRequest`. The `Headless.Captcha.AspNetCore` filters send a plain `CaptchaVerifyRequest` and never forward a client's `idempotency_key`, so a retried request needs a fresh token.
- **No retry or redirects.** The siteverify POST is never retried, a host-wide resilience handler is removed from this client, and automatic HTTP redirects are disabled on the primary handler, as for reCAPTCHA.
- **HTTP failure.** Logged as for reCAPTCHA: a warning with the status code, and the body only in Development.
- **Tag helpers.** `<turnstile-script>` (properties `ScriptAsync`, `ScriptDefer`, `ExplicitRender`, `Onload`) renders `turnstile/v0/api.js`. `<turnstile-widget>` renders `<div class="cf-turnstile" data-sitekey="…">`, merging `cf-turnstile` into any existing `class` attribute. The widget's `data-language` defaults to the value from `ICaptchaLanguageCodeProvider`.
- **Widget attributes.** Each `<turnstile-widget>` attribute renders the matching Cloudflare `data-*` attribute. An unset or blank attribute renders nothing, so Cloudflare's default applies. Booleans render as `true` or `false`, and numbers use the invariant culture.

  | Razor attribute | Renders | Values |
  | --- | --- | --- |
  | `theme`, `size` | `data-theme`, `data-size` | `light`, `dark`, `auto`; `normal`, `compact`, `flexible` |
  | `action`, `c-data`, `language` | `data-action`, `data-cdata`, `data-language` | Free text |
  | `appearance` | `data-appearance` | `always`, `execute`, `interaction-only` |
  | `execution` | `data-execution` | `render`, `execute` |
  | `retry`, `retry-interval` | `data-retry`, `data-retry-interval` | `auto`, `never`; milliseconds below 900000 |
  | `refresh-expired`, `refresh-timeout` | `data-refresh-expired`, `data-refresh-timeout` | `auto`, `manual`, `never` |
  | `response-field`, `response-field-name` | `data-response-field`, `data-response-field-name` | `true`, `false`; the hidden input's name |
  | `tab-index` | `data-tabindex` | An integer |
  | `feedback-enabled` | `data-feedback-enabled` | `true`, `false` |
  | `callback`, `error-callback`, `expired-callback`, `timeout-callback`, `before-interactive-callback`, `after-interactive-callback`, `unsupported-callback` | The matching `data-*-callback` | A global JavaScript function name |

  When you set `response-field-name`, add the same name to `CaptchaAspNetCoreOptions.FormFieldNames`, or the filters do not find the token.
- **Test keys.** `TurnstileTestKeys` holds Cloudflare's dummy keys: sitekeys that always pass, always block, or force an interactive challenge, secrets that pass, fail, or report the token as spent for `DummyToken`, and `DummyToken`, the token every dummy sitekey produces. A production secret rejects `DummyToken`. Dummy-secret responses always report `hostname = "example.com"` and no `action`, so leave `ExpectedAction` unset and leave `ExpectedHostName` unset (or set `"example.com"`) when testing with dummy keys. Use `AlwaysPassesVisibleSiteKey` with `AlwaysPassesSecret` in development, and `AlwaysFailsSecret` to test the refusal path.

---

## Headless.Captcha.AspNetCore

Minimal API and MVC filters that verify a CAPTCHA token before the endpoint binds its body, and refuse the request with a localized `ProblemDetails`.

### Setup

```bash
dotnet add package Headless.Captcha.AspNetCore
```

Register a provider with `AddHeadlessCaptcha`, then the filter options with `AddHeadlessCaptchaAspNetCore`. It takes no argument (binds `Headless:Captcha:AspNetCore` / `CaptchaAspNetCoreOptions.SectionPath` when `IConfiguration` is registered, or uses defaults), `IConfiguration`, `Action<CaptchaAspNetCoreOptions>`, or `Action<CaptchaAspNetCoreOptions, IServiceProvider>`. `Headless.Captcha.AspNetCore` ships a generated `ConfigurationSchema.json`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

```csharp
using Headless.Captcha;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessCaptcha(captcha =>
    captcha
        .UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile"))
        .AddNamed(
            "recaptcha",
            i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3"))
        )
);
builder.Services.AddHeadlessCaptchaAspNetCore(builder.Configuration.GetSection("Headless:Captcha:AspNetCore"));

var app = builder.Build();

app.UseForwardedHeaders(); // behind a proxy, so RemoteIp is the client's address

app.MapPost("/login", (LoginRequest request) => Results.Ok()).RequireCaptcha(action: "login");

var forms = app.MapGroup("/forms").RequireCaptcha();
forms.MapPost("/contact", (ContactRequest request) => Results.Ok());
forms.MapGet("/health", () => Results.Ok()).SkipCaptcha();

app.MapControllers();
app.Run();

[ApiController]
[Route("account")]
public sealed class AccountController : ControllerBase
{
    [HttpPost("register")]
    [RequireCaptcha(ExpectedAction = "register", ProviderName = "recaptcha")]
    public IActionResult Register([FromForm] RegisterRequest request) => Ok();
}
```

A browser form posts the widget's hidden field (`cf-turnstile-response` or `g-recaptcha-response`). A script or mobile client sends the token in the `X-Captcha-Token` header.

**Verify:** send a request to a protected endpoint with no token and assert `400` with `error.code` equal to `g:captcha_required`. Then send `TurnstileTestKeys.DummyToken` against a host configured with `AlwaysPassesSecret` (leaving `ExpectedHostName` unset or `"example.com"`) to an endpoint with no `action:` requirement (such as `/forms/contact`, because Cloudflare's dummy secret returns no `action`) and assert the endpoint's own response. A host that forgot `AddHeadlessCaptcha` fails every protected request with `InvalidOperationException`.

### Configuration

```csharp
options.HeaderName = "X-Captcha-Token"; // default; read first
options.FormFieldNames.Add("captcha"); // default empty: cf-turnstile-response, then g-recaptcha-response
options.AllowFormToken = true; // default; false reads no body at all
options.AllowMultipartFormToken = false; // default; true buffers every uploaded file before the check
options.MaxFormBodyBytes = 64 * 1024; // default; a larger urlencoded body is refused
options.MaxTokenLength = 4096; // default; a longer token is refused without calling the provider
options.DefaultProviderName = null; // default: the default provider; set to verify against a named one
```

- `HeaderName` must not be empty, and no `FormFieldNames` entry may be empty.
- `MaxFormBodyBytes` and `MaxTokenLength` must be greater than zero.
- `DefaultProviderName` is `null` or a provider name; a blank name fails validation.
- Setting `FormFieldNames` replaces the two defaults. List both widget fields when a page can render either.

### Design and runtime behavior

- **Order.** `RequireCaptcha()` wraps the endpoint's request delegate, and `[RequireCaptcha]` is an MVC resource filter. Both run before model binding, so a malformed body without a token answers `g:captcha_required`, not a binding error.
- **Token source.** The header wins. A whitespace-only header or form field value is treated as absent, so lookup falls through to the form or the next configured form field. Without a header token, an `application/x-www-form-urlencoded` body is read up to `MaxFormBodyBytes`, then a `multipart/form-data` body when `AllowMultipartFormToken` is `true`. The parsed form stays cached, so `[FromForm]` binding still works. Two header values or two values of one form field are refused.
- **Responses.** Every refusal is a `ProblemDetails` with `error.code` and a `detail` localized for the request culture in English, Arabic, and Egyptian Arabic. When the host registers `IProblemDetailsCreator`, it builds the response and promotes the localized error description to `detail`.

  | Status | `error.code` | When |
  | --- | --- | --- |
  | `400` | `g:captcha_required` | No token in the header or the form. |
  | `400` | `g:invalid_captcha` | The provider rejected the token, its action differs from the expected action, the token is longer than `MaxTokenLength`, or the body is unreadable or larger than `MaxFormBodyBytes`. |
  | `503` | `g:captcha_unavailable` | The verifier threw, for example `HttpRequestException` on an outage. A warning is logged. |

  `CaptchaErrors.Codes` holds the three codes (namespace `Headless.Captcha`).
- **Fail closed.** A missing `AddHeadlessCaptcha` registration or an unknown provider name throws `InvalidOperationException` on every protected request, before the token is read. A verifier exception after the client disconnected propagates instead of answering `503`.
- **Provider.** `RequireCaptcha(providerName: "name")` and `[RequireCaptcha(ProviderName = "name")]` verify through `ICaptchaProvider.GetVerifier(name)`. Without a name, `DefaultProviderName` applies, then the default `ICaptchaVerifier`. reCAPTCHA v2 reports no `action`, so setting `action` or `ExpectedAction` on an endpoint verified by a v2 provider refuses every token.
- **Combined requirements.** Every requirement on an endpoint applies: a group's and its endpoint's, a controller's and its action's, a global MVC filter registration (`MvcOptions.Filters.Add<RequireCaptchaAttribute>()` or `AddService<RequireCaptchaAttribute>()`), or a `MapControllers().RequireCaptcha()` convention's and an attribute's. Each provider sees the token once per request, because tokens are single-use, and each requirement adds its own action check. A group requiring `"login"` and an endpoint requiring `"signup"` refuse every token.
- **Skip.** `SkipCaptcha()` on a Minimal API endpoint or group and `[SkipCaptcha]` on a controller or action turn the check off, in any order and at any level. Implement `ISkipCaptchaMetadata` on your own attribute for the same effect.
- **Request sent.** The filters send a plain `CaptchaVerifyRequest` with the token and the client address. An IPv4 address on a dual-stack socket is sent as IPv4. The filters never send a Turnstile `IdempotencyKey`, so a client cannot replay its own token.
