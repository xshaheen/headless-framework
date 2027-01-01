# Headless.Notifications.Resend

Resend delivery callbacks for `Headless.Notifications`.

## Why use this package

Resend posts email events to your endpoint. This package verifies the signature and records whether the email was delivered, opened, bounced, or marked as spam. You write no webhook code: call `setup.UseResendCallbacks()` and map one endpoint with `Headless.Notifications.AspNetCore`.

## Install

```bash
dotnet add package Headless.Notifications.Resend
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsresend)
