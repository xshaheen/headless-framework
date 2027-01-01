# Headless.Notifications.Ses

Amazon SES delivery callbacks for `Headless.Notifications`.

## Why use this package

Amazon SNS posts SES events to your endpoint. This package verifies the signature, confirms the topic's subscription, and records whether the email was delivered, opened, bounced, or marked as spam. You write no webhook code: call `setup.UseSesCallbacks()` and map one endpoint with `Headless.Notifications.AspNetCore`.

## Install

```bash
dotnet add package Headless.Notifications.Ses
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsses)
