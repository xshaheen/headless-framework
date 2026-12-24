# Headless.Sms.Testing

Record single and bulk SMS sends in memory without contacting a provider.

## Why use this package

Script a refusal followed by a success for one recipient and verify that a retry produced two attempts and one acceptance. Wait for matching attempts without polling.

## Install

```bash
dotnet add package Headless.Sms.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [SMS guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/sms.md#headlesssmstesting)
