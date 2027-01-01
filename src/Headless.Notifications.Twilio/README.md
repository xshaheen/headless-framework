# Headless.Notifications.Twilio

Twilio SMS delivery callbacks for `Headless.Notifications`.

## Why use this package

Twilio posts status callbacks to your endpoint. This package verifies the signature with the options of your Twilio sender and records whether the message was delivered or failed, with Twilio's error code. You write no webhook code: call `setup.UseTwilioCallbacks()` and map one endpoint with `Headless.Notifications.AspNetCore`.

## Install

```bash
dotnet add package Headless.Notifications.Twilio
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationstwilio)
