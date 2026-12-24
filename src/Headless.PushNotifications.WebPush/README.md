# Headless.PushNotifications.WebPush

Standard Web Push (VAPID / RFC 8292, `aes128gcm` / RFC 8291, RFC 8030) implementation of `IPushNotificationService` for browser push subscriptions without a Firebase project.

## Why use this package

Delivers encrypted push messages directly to browser push services using VAPID authentication and RFC 8291 `aes128gcm` payload encryption over HTTPS. Accepts browser `PushSubscription.toJSON()` strings as client identifiers, retries transient push-service faults (`429`, `5xx`, timeouts), reports `404` and `410` as `Unregistered`, and keeps subscription endpoints and keys out of logs.

## Install

```bash
dotnet add package Headless.PushNotifications.WebPush
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Push Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/push-notifications.md#headlesspushnotificationswebpush)
