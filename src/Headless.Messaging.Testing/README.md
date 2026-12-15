# Headless.Messaging.Testing

In-process test harness for asserting on published, consumed, faulted, and exhausted messages without external infrastructure.

## Why use this package

Run the messaging pipeline in memory and await a publish, consumption, or storage transition. With the built-in stores, you can also seed an outbox backlog, inspect serialized rows and replay lineage, or inject a failure during an enlisted write.

## Install

```bash
dotnet add package Headless.Messaging.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Messaging guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/messaging/test-harness.md#headlessmessagingtesting)
