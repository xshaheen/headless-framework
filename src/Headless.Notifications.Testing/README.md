# Headless.Notifications.Testing

Testing harness for `Headless.Notifications`: observe and assert what was dispatched per recipient and channel, inspect send-ledger states, wait on send completion without polling delays, and supply inline renderers and recipient resolvers in tests.

## Why use this package

Call `services.AddNotificationTestHarness()` in your test host to record every dispatch, attempt, callback, and sweep alongside ledger inspection via `NotificationTestHarness`.

## Install

```bash
dotnet add package Headless.Notifications.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationstesting)
