# Headless.Captcha.AspNetCore

Minimal API and MVC filters that verify a CAPTCHA token before the endpoint reads its body, and refuse the request with a localized `ProblemDetails` when the token is missing, invalid, or cannot be checked.

## Why use this package

Calling `ICaptchaVerifier` inside each handler runs after model binding, repeats the same refusal code on every endpoint, and is easy to forget on one route. This package adds `RequireCaptcha()` for Minimal API endpoints and route groups and `[RequireCaptcha]` for MVC controllers and actions. Both read the token from a header or a form field, verify it once per request through the providers `Headless.Captcha` registers (Turnstile, reCAPTCHA), check the expected action, and fail closed with `400` or `503` error codes your client can branch on.

## Install

```bash
dotnet add package Headless.Captcha.AspNetCore
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Captcha guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/captcha.md#headlesscaptchaaspnetcore)
