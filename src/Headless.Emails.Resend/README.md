# Headless.Emails.Resend

Resend REST API implementation of the email sending abstractions (`IEmailSender` and `IBatchEmailSender`).

## Why use this package

Provides lightweight email delivery via Resend's REST API (`POST /emails` and `POST /emails/batch`) with native support for `ReplyTo`, custom `Headers`, `Tags`, `IdempotencyKey`, inline CID attachments, and batch sending, without a third-party SDK dependency.

## Install

```bash
dotnet add package Headless.Emails.Resend
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Email guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/emails.md#headlessemailsresend)
