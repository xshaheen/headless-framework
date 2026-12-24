# Headless.Messaging.ClaimCheck

Blob claim check for the Headless messaging system.

## Why use this package

Stores a message body larger than its lane's threshold in an `IBlobStorage` container, and sends only a verified reference through the outbox, the inbox, and the broker. Large documents and reports then fit under broker size limits and stay out of the message tables. Lanes opt in one at a time, retention is checked against the replay window at startup, and a cleanup pass deletes expired bodies unless a store lifecycle rule does.

## Install

```bash
dotnet add package Headless.Messaging.ClaimCheck
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Messaging guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/messaging/claim-check.md#headlessmessagingclaimcheck)
