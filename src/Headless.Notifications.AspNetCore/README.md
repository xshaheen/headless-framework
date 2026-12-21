# Headless.Notifications.AspNetCore

ASP.NET Core Minimal API and MVC helpers for receiving notification delivery-status webhook callbacks.

## Why use this package

Expose HTTP delivery-status callback endpoints (`MapNotificationCallback` for Minimal API or `ProcessNotificationCallbackAsync` for MVC controllers) that capture bounded raw request bodies verbatim for signature verification and forward them to `INotificationCallbackProcessor`.

## Install

```bash
dotnet add package Headless.Notifications.AspNetCore
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsaspnetcore)
