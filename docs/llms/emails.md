---
domain: Email
packages: Emails.Abstractions, Emails, Emails.Aws, Emails.Azure, Emails.Dev, Emails.Mailkit, Emails.Resend, Emails.Testing
---

# Email

> Provider-agnostic email sending through `IEmailSender` and optional `IBatchEmailSender`, with providers for Azure Communication Services, AWS SES, SMTP (MailKit), Resend, and development.

## Orientation

Install `Headless.Emails.Abstractions` and one provider package. Each provider package brings `Headless.Emails`, which owns `AddHeadlessEmails`.

| Need | Package | Call |
| --- | --- | --- |
| Local development, tests | `Headless.Emails.Dev` | `UseDevelopment()` captures each email in an in-memory inbox (`IEmailCaptureStore`), and optionally a file. `UseNoop()` discards it. Both implement `IBatchEmailSender`. |
| Azure | `Headless.Emails.Azure` | `UseAzure(...)` sends through Azure Communication Services (ACS) Email. |
| AWS | `Headless.Emails.Aws` | `UseAwsSes(awsOptions)` sends through AWS SES v2. |
| Any SMTP server | `Headless.Emails.Mailkit` | `UseMailkit(...)` sends over pooled SMTP connections and implements `IBatchEmailSender`. |
| Resend | `Headless.Emails.Resend` | `UseResend(...)` sends through the Resend REST API with native idempotency keys, tags, and `IBatchEmailSender`. |

Register every sender in one `AddHeadlessEmails` call: an optional **default** sender, chosen by a `Use*` call on the setup builder, plus any number of **named** senders added with `setup.AddNamed(name, i => i.Use…())`. Inject `IEmailSender` for the default. Resolve a named sender with `[FromKeyedServices("name")] IEmailSender` or `IEmailSenderProvider.GetSender("name")`.

```csharp
builder.Services.AddHeadlessEmails(setup =>
{
    if (builder.Environment.IsDevelopment())
    {
        setup.UseDevelopment("emails.txt");
    }
    else
    {
        setup.UseMailkit();
    }
});
```

**Verify:** start the host. A provider with invalid options (Mailkit, Azure, Resend) fails the start with `OptionsValidationException`. Under `RunHeadlessAsync`, `dotnet MyApp.dll check` prints `check failed: ...` and exits 1 for the same mistake. Validation proves the options are present, not that the credentials work: send one email and assert `response.Success`.

## Agent Rules

- Call `AddHeadlessEmails` once per service collection. A second call, or more than one default `Use*` call in the delegate, throws `InvalidOperationException` at registration. Zero defaults is allowed: the unkeyed `IEmailSender` is then not registered, and the host resolves senders by name only.
- The `Use*` calls are `UseAzure`, `UseAwsSes`, `UseMailkit`, `UseResend`, `UseDevelopment`, and `UseNoop`. Each one is available on the setup builder (default) and on each named instance.
- Resolve `IBatchEmailSender` (or check `sender is IBatchEmailSender`) only when batch sending is needed. Only `UseResend`, `UseMailkit`, `UseDevelopment`, and `UseNoop` register `IBatchEmailSender` (unkeyed for default, keyed for named). `UseAwsSes` and `UseAzure` do not register it; loop `IEmailSender.SendAsync` for those providers.
- Give each named sender a non-empty name that is unique in the call, and exactly one provider. A blank name throws `ArgumentException`. A duplicate name, or zero or several providers in one named instance, throws `InvalidOperationException`.
- Resolve a named sender with `IEmailSenderProvider.GetSender(name)`, which throws `InvalidOperationException` for an unregistered name, or `GetSenderOrNull(name)`, which returns `null`. To validate a name from outside input, check `IEmailSenderProvider.RegisteredNames` first. `IEmailSenderProvider` never returns the default sender, and `RegisteredNames` does not list it.
- Gate `UseDevelopment` (inbox) and `UseNoop` (discard) on `builder.Environment.IsDevelopment()`. To test refusals and retries, inject [RecordingEmailSender](#headlessemailstesting) directly.
- Read development captures through `IEmailCaptureStore`. Use `WaitForEmailAsync` for one matching email and `WaitForChangeAsync` for a live feed. Avoid polling `Query` or parsing the file.
- Set both `From` and `Destination` on `SendSingleEmailRequest`; they are `required`. Set `MessageHtml`, `MessageText`, or both. A request with neither body throws `InvalidOperationException`, and invalid header names (outside printable US-ASCII `0x21..0x7E` or containing `:`), header values, tags, `IdempotencyKey`, or attachment `ContentId` values (blank or containing CR/LF) throw `ArgumentException` from every sender except `UseNoop`.
- Set `EmailRequestAttachment.ContentId` to the bare CID (for example `"logo"`, referenced in HTML as `<img src="cid:logo">`) for inline embedded images. Enclosing angle brackets (`<logo>`) are normalized automatically.
- Check the provider capability matrix before relying on `Tags` or `IdempotencyKey`: unsupported providers silently ignore them so portable callers do not break when swapping providers.
- For branded or RTL HTML email bodies, render a typed Razor template with `Headless.HtmlRendering` (`renderer.RenderEmailAsync<TTemplate, TModel>(...)`, [HTML Rendering](html-rendering.md#composing-with-headlessemails)) to populate both `MessageHtml` and `MessageText`, keeping `Subject` in `Headless.Resources.Generator` catalogs.
- Check `response.Success` after every `SendAsync`. The build warns about a response that nothing reads ([`HF3001`](diagnostics.md#hf3001)). A provider or transport failure returns a failed `SendSingleEmailResponse` with a non-null `FailureError`. Only cancellation by your token and argument validation throw.
- Keep an attachment's `File` memory unchanged until `SendAsync` returns. The providers read it during the send, without a copy.
- With `Headless.Emails.Azure`, verify and link the sender domain in the Communication Services resource. An unverified sender returns a failed response at send time. Nothing checks it earlier.

---

## Core Concepts

### Request and response

`SendSingleEmailRequest` is an immutable record:

| Property | Type | Notes |
| --- | --- | --- |
| `From` | `EmailRequestAddress` | Required. A `string` converts implicitly. |
| `Destination` | `EmailRequestDestination` | Required. `ToAddresses` is required. `CcAddresses` and `BccAddresses` default to empty. |
| `Subject` | `string` | Required. |
| `MessageHtml` | `string?` | Set at least one body. |
| `MessageText` | `string?` | Set at least one body. |
| `ReplyTo` | `IReadOnlyList<EmailRequestAddress>` | Default empty. Supported by all real providers. |
| `Headers` | `IReadOnlyDictionary<string, string>` | Default empty. Custom RFC 5322 headers (e.g., `List-Unsubscribe`, `In-Reply-To`, `References`). Keys must be printable US-ASCII (`0x21..0x7E`, excluding `:`); values must be non-empty without CR/LF. Supported by all real providers. |
| `Tags` | `IReadOnlyDictionary<string, string>` | Default empty. Provider metadata tags. Supported natively by AWS SES, Resend, and Dev; silently ignored by Azure ACS and MailKit. AWS SES and Resend accept ASCII `[A-Za-z0-9_-]`, max 256 chars. |
| `IdempotencyKey` | `string?` | Default `null`. Deduplication key for retried sends. Supported natively by Resend (`Idempotency-Key` header, max 256 chars) and captured by Dev; silently ignored by AWS SES, Azure ACS, and MailKit. |
| `Attachments` | `IReadOnlyList<EmailRequestAttachment>` | Default empty. Each has `Name`, `File` (`ReadOnlyMemory<byte>`), optional `ContentType`, and optional `ContentId` for inline CID images (`<img src="cid:logo">`). |

`EmailRequestAddress` takes an optional display name: `new EmailRequestAddress("a@example.com", "Alice")`, or a bare string. When `ContentType` is `null`, the provider derives it from `Name`, falling back to `application/octet-stream`. `EmailAttachmentContentType.Resolve(fileName)` in `Headless.Emails` applies the same rule if you need the value yourself.

### Batch sending

Resolve `IBatchEmailSender` directly (or `[FromKeyedServices("name")] IBatchEmailSender`, or test `sender is IBatchEmailSender`) to send multiple distinct emails in one call.

`SendBatchEmailRequest` carries `Emails` (`required IReadOnlyList<SendSingleEmailRequest>`, non-empty), optional `IdempotencyKey`, and `ValidationMode` (`EmailBatchValidationMode.Permissive` default for per-item partial success, or `EmailBatchValidationMode.Strict` for all-or-nothing server validation where supported).

`SendBatchEmailResponse` carries `Results` (`IReadOnlyList<SendSingleEmailResponse>`, 1-to-1 in request order), `SuccessCount`, `FailureCount`, `AllSucceeded`, and `AnySucceeded`.

### Provider capability matrix

| Capability | AWS SES | Azure ACS | MailKit | Resend | Dev | Noop |
| --- | --- | --- | --- | --- | --- | --- |
| `ReplyTo` | Native | Native | Native | Native | Captured + `.eml` | Ignored |
| `Headers` | Native (`<= 15` Simple; `> 15` Raw MIME) | Native | Native | Native | Captured + `.eml` | Ignored |
| Inline `ContentId` | Native (Raw MIME) | Native | Native | Native | Captured + `.eml` | Ignored |
| `Tags` | Native (`EmailTags`) | Ignored | Ignored | Native (`tags`) | Captured + `X-Headless-Tag` | Ignored |
| `IdempotencyKey` | Ignored | Ignored | Ignored | Native (`Idempotency-Key`) | Captured + `X-Headless-Idempotency-Key` | Ignored |
| `IBatchEmailSender` | Not implemented | Not implemented | Pooled single-connection batch | Native (`POST /emails/batch`, no attachments) | Implemented | Implemented |

`SendSingleEmailResponse` has `Success`, `ProviderMessageId`, `FailureError`, `FailureKind`, `FailureCode`, and `RetryAfter`:

- On success, `ProviderMessageId` holds the backend's id when it returns one: the SES message id, the ACS operation id, the Resend email id, or the SMTP server's final response (otherwise `null`), `FailureKind` is `EmailFailureKind.None`, and `RetryAfter` is `null`.
- On failure, `FailureError` is non-null (the compiler knows this after `if (!response.Success)`, so you need no null check), `FailureKind` classifies the cause (`Unknown`, `Transient`, `RateLimited`, `InvalidRecipient`, `AuthFailure`, `QuotaExceeded`, `MessageRejected`), and `RetryAfter` (`TimeSpan?`) holds the provider-advised retry delay when returned (for example HTTP `Retry-After` or Resend `ratelimit-reset` on `429` / `503`).
- `FailureCode` is the provider's own error code, or `null` when it gave none: the SES error code (`MessageRejected`), the ACS error code, the SMTP status number (`550`), or the Resend error name (`validation_error`). Store or report this value instead of `FailureError`, which can repeat the address the provider rejected.
- Build responses in a test double with `SendSingleEmailResponse.Succeeded(providerMessageId)`, `Failed(reason, failureKind = Unknown, retryAfter = null, failureCode = null)` (a blank reason throws `ArgumentException`, a negative delay throws `ArgumentOutOfRangeException`), or `FromException(exception, failureKind = Unknown, retryAfter = null, failureCode = null)`. Use `EmailFailureKinds.FromException(exception)` in custom providers to classify pre-send transport faults consistently.

### Default and named senders

```csharp
builder.Services.AddHeadlessEmails(setup =>
{
    setup.UseAwsSes(awsOptions); // default (optional)
    setup.AddNamed("marketing", i => i.UseMailkit()); // keyed "marketing", binds Headless:Emails:Mailkit:marketing
    setup.AddNamed("alerts", i => i.UseAzure()); // keyed "alerts", binds Headless:Emails:Azure:alerts
});
```

`Headless.Emails.Azure`, `Headless.Emails.Dev`, `Headless.Emails.Mailkit`, and `Headless.Emails.Resend` ship generated `ConfigurationSchema.json` files for `appsettings.json` completion and typo checking under `Headless:Emails:{Provider}` (`*Options.SectionPath`), with strict validation for named `Headless:Emails:{Provider}:{name}` sub-sections; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). Parameterless `Use*()` overloads bind those canonical sections on both default and named builders (named instances read only their own sub-section and never inherit default values), while `IConfiguration` and delegate overloads remain available for custom sections or code configuration.

- The default resolves as the unkeyed `IEmailSender`. Every sender is a singleton.
- A named sender resolves as a keyed `IEmailSender` under its name, and through `IEmailSenderProvider`.
- Each named sender owns its options and backend client: its own MailKit connection pool, ACS `EmailClient`, or SES client. Two named senders never share configuration, and no named sender reads the default's options.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Emails.Azure` | You run on Azure and want managed-identity auth. | You need SMTP portability. | `SendAsync` waits for ACS to reach a terminal status. Managed-domain sends are limited to 5 per minute. The sender display name is ignored. |
| `Headless.Emails.Aws` | You run on AWS and use SES. | You need SMTP portability. | A send without attachments uses the SES structured API; a send with attachments goes as raw MIME. |
| `Headless.Emails.Mailkit` | You send through any SMTP server (SendGrid, Gmail, Outlook, on-premises). | You want a provider API with delivery events. | Pooled connections amortize connect and TLS cost, including across `IBatchEmailSender` sends. |
| `Headless.Emails.Resend` | You want Resend's transactional REST API with native `Idempotency-Key`, tags, and batch sending. | You need attachments inside a single batch HTTP call. | Zero third-party SDK dependencies. Resend's batch API rejects attachments; send emails with attachments via `SendAsync`. |
| `Headless.Emails.Dev` | Local development, CI, tests. | Production. | No delivery. `UseDevelopment` captures in memory and optionally a file. `UseNoop` discards. |

---

## Headless.Emails.Abstractions

The `IEmailSender` contract, the request and response types, and `IEmailSenderProvider`.

### Setup

```bash
dotnet add package Headless.Emails.Abstractions
```

```csharp
public sealed class NotificationService(IEmailSender emailSender, ILogger<NotificationService> logger)
{
    public async Task SendWelcomeEmailAsync(string to, string name, CancellationToken ct)
    {
        var response = await emailSender
            .SendAsync(
                new SendSingleEmailRequest
                {
                    From = "noreply@example.com",
                    Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress(to)] },
                    Subject = "Welcome!",
                    MessageHtml = $"<h1>Hello {name}!</h1>",
                    MessageText = $"Hello {name}!",
                },
                ct
            )
            .ConfigureAwait(false);

        if (!response.Success)
        {
            logger.LogError("Failed to send email: {Error}", response.FailureError);
        }
    }
}
```

**Verify:** in a test, register `UseDevelopment()`, call your code, and assert that `response.Success` is `true` and `IEmailCaptureStore.Query(new())` returns an email with the subject.

### Design and runtime behavior

- `IEmailSender.SendAsync(SendSingleEmailRequest, CancellationToken)` returns `ValueTask<SendSingleEmailResponse>`.
- `IEmailSenderProvider` has `GetSender(name)`, `GetSenderOrNull(name)`, and `RegisteredNames` (`IReadOnlySet<string>`). Both methods throw `ArgumentException` for a blank name.

---

## Headless.Emails

The registration entry point, `AddHeadlessEmails`. Each provider package references it.

### Setup

```bash
dotnet add package Headless.Emails
```

```csharp
builder.Services.AddHeadlessEmails(setup =>
{
    setup.UseNoop(); // default (optional)
    setup.AddNamed("marketing", i => i.UseNoop()); // keyed "marketing"
});

var marketing = provider.GetRequiredService<IEmailSenderProvider>().GetSender("marketing");
```

**Verify:** a registration mistake throws from `AddHeadlessEmails`, before the host builds. In a test, assert that `IEmailSenderProvider.RegisteredNames` contains each named sender.

### Design and runtime behavior

- `AddHeadlessEmails(Action<HeadlessEmailsSetupBuilder>)` registers `IEmailSenderProvider`, then the default sender when one is configured, then each named sender.
- A setup that throws leaves the service collection unchanged.
- `HeadlessEmailsSetupBuilder` carries no shared options. Each provider binds its own options in its `Use*` call.
- The package references `MimeKit.Core`, not the `MimeKit` meta-package, so it brings no S/MIME, PGP, DKIM, or ARC support and no BouncyCastle. If your app signs or encrypts messages with MimeKit, reference `MimeKit.Cryptography` yourself and call `CryptographyModule.Initialize()` at startup.

---

## Headless.Emails.Aws

The AWS SES v2 provider (`AWSSDK.SimpleEmailV2`), plus typed contracts for SES event notifications and a verifier for events that Amazon SNS posts to an HTTPS endpoint.

### Setup

```bash
dotnet add package Headless.Emails.Aws
```

`UseAwsSes(AWSOptions?, string? configurationSetName = null)` takes the AWS SDK options. Pass `null` to use the `AWSOptions` already registered in DI, or the AWS SDK defaults. Name a configuration set when you need bounce and complaint events: see [Email event tracking](#email-event-tracking).

```csharp
using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;

var builder = WebApplication.CreateBuilder(args);

// From configuration: AWS:Region, and credentials from the standard AWS chain.
var awsOptions = builder.Configuration.GetAWSOptions();
builder.Services.AddHeadlessEmails(setup => setup.UseAwsSes(awsOptions));

// Or explicit credentials:
// setup.UseAwsSes(new AWSOptions { Region = RegionEndpoint.USEast1, Credentials = new BasicAWSCredentials("accessKey", "secretKey") });

// Or as a named sender, keyed "ses":
// setup.AddNamed("ses", i => i.UseAwsSes(awsOptions));

// Or with a configuration set, on either builder:
// setup.UseAwsSes(awsOptions, "transactional");
```

```json
{
  "AWS": {
    "Region": "us-east-1"
  }
}
```

**Verify:** no startup signal; SES options are not validated. Send one email and assert `response.Success`. A wrong region, an unverified sender, or a missing credential returns a failed response with the SES error message in `FailureError`.

### Design and runtime behavior

- **Failures.** Every SES rejection, such as a rejected message, an unverified `MAIL FROM` domain, a suspended account, or throttling, returns a failed response carrying the SES error message. On success, `ProviderMessageId` is the SES message id.
- **Configuration set.** Each sender sends its own `configurationSetName` with every message. Without one, SES uses the sending identity's default configuration set, or none. A blank name throws `ArgumentException` at registration. A name SES does not know returns a failed response at send time.
- **BCC.** BCC recipients go in the SES envelope. On the raw MIME path the `Bcc` header is removed, so recipients never see each other.
- **Display names.** Sender and recipient display names are sent as RFC 5322 mailboxes: a name with `,`, `"`, `<`, or `;` is quoted, and a non-ASCII name is RFC 2047 encoded.
- **Logging.** A failure logs the SES error code, HTTP status, and request id. It never logs addresses or the exception message, which can contain a rejected address.
- **Client.** The default sender registers `IAmazonSimpleEmailServiceV2` only if none is registered yet, so a client you register first wins. A named sender builds its own keyed client, from the options you pass, else the `AWSOptions` in DI, else the `AWS` configuration section.

### Email event tracking

SES publishes sending events (delivery, bounce, complaint, open, click, and others) only for messages sent with a configuration set, to that set's event destinations, such as an Amazon SNS topic. Name the set in `UseAwsSes(awsOptions, "transactional")`, or give the sending identity a default one.

The `Headless.Emails.Aws.Tracking` namespace has typed contracts for the event JSON. When SNS posts the events to your HTTPS endpoint, use `SesWebhookVerifier`, described in the next section. When you read them from SQS or a Lambda, you own the transport: deserialize the event record yourself.

Every property has an explicit `[JsonPropertyName]`, so deserialization works with any `JsonSerializerOptions`. Unknown fields are kept, not rejected.

```csharp
using System.Text.Json;
using Headless.Emails.Aws.Tracking;

// `body` is the SES event record JSON (the SNS message body).
var notification = JsonSerializer.Deserialize<EmailTrackingNotification>(body);

switch (notification?.EventType)
{
    case EmailEventTypes.Bounce:
        foreach (var recipient in notification.Bounce!.BouncedRecipients)
        {
            if (notification.Bounce.BounceType == BounceTypes.Permanent)
            {
                // Permanent (hard) bounce: suppress this address.
            }
        }
        break;

    case EmailEventTypes.Complaint:
        // notification.Complaint!.ComplainedRecipients
        break;

    case EmailEventTypes.Delivery:
        // notification.Delivery!.Recipients / Timestamp
        break;

    case EmailEventTypes.Open:
    case EmailEventTypes.Click:
        // notification.Open! / notification.Click!
        break;
}
```

Correlate an event with a send through `notification.Mail.MessageId`, which equals the send's `ProviderMessageId`.

### Receive SES events over an SNS HTTPS subscription

An SNS endpoint is public, and any AWS account can have SNS sign a message for its own topic. `SesWebhookVerifier` accepts a message only when its signed topic is one you configured and its signature is valid. For emails sent through Headless notifications, install [Headless.Notifications.Ses](notifications.md#headlessnotificationsses) instead of writing this endpoint. Never deserialize the posted body into `EmailTrackingNotification` directly: the body is an SNS envelope, so `EventType` is null, and nothing has checked who sent it.

1. In AWS, create a **standard** SNS topic and set its `SignatureVersion` attribute to `2`. New topics use version 1 (SHA-1), which the verifier refuses. Set `AllowSignatureVersion1` only while you cannot change the topic.
2. Add the topic as an event destination of the configuration set your sender names.
3. Register the verifier. The host does not need `UseAwsSes`.

   ```csharp
   builder.Services.AddHeadlessSesWebhooks(); // binds Headless:Emails:AwsSesWebhook
   ```

   ```json
   {
     "Headless": {
       "Emails": {
         "AwsSesWebhook": {
           "TopicArns": ["arn:aws:sns:us-east-1:123456789012:ses-events"]
         }
       }
     }
   }
   ```

4. Map the endpoint and deploy it.

   ```csharp
   using Headless.Emails.Aws.Tracking;

   app.MapPost(
           "/webhooks/ses",
           async (HttpRequest request, SesWebhookVerifier verifier, CancellationToken cancellationToken) =>
           {
               // SNS posts text/plain, so read the raw body. Do not bind it as JSON.
               using var reader = new StreamReader(request.Body);
               var body = await reader.ReadToEndAsync(cancellationToken);
               var result = await verifier.VerifyAsync(body, cancellationToken);

               if (!result.IsVerified)
               {
                   // SNS retries a 5xx. It drops a message answered with 4xx.
                   return result.Status is SesWebhookStatus.CertificateUnavailable
                       ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                       : Results.StatusCode(StatusCodes.Status403Forbidden);
               }

               if (result.Message.Type is SesWebhookMessageType.SubscriptionConfirmation)
               {
                   return await verifier.ConfirmSubscriptionAsync(result.Message, cancellationToken)
                       ? Results.Ok()
                       : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
               }

               if (result.Message.Notification is { } notification)
               {
                   // Skip result.Message.MessageId if you already handled it, then switch on notification.EventType.
               }

               return Results.Ok();
           }
       )
       .AllowAnonymous();
   ```

5. Subscribe the endpoint's HTTPS URL to the topic. Leave **raw message delivery** off, because a raw body carries no signature.
6. Attach a dead-letter queue to the subscription. By default SNS retries a failed HTTPS delivery only 3 times, 20 seconds apart, and then discards the event. To cover a longer outage without a queue, raise the retries in the subscription's delivery policy.

**Verify:** the subscription changes from "Pending confirmation" to "Confirmed" in the SNS console. Then send an email to `bounce@simulator.amazonses.com` and assert that the endpoint receives a `Bounce` event whose `Mail.MessageId` equals the send's `ProviderMessageId`. A missing or malformed topic ARN, a subscription ARN, or a FIFO topic ARN fails the start with `OptionsValidationException`.

| Outcome | Meaning | Answer |
| --- | --- | --- |
| `Verified` | Authentic, from a configured topic. `Message` is set. | 2xx after you handled it |
| `Refused` | Not authentic, or not accepted. `RefusalReason` says why: `MalformedMessage`, `UnknownTopic`, `UnsupportedSignatureVersion`, `UntrustedCertificateUrl`, `UntrustedSubscribeUrl`, or `InvalidSignature`. | 4xx |
| `CertificateUnavailable` | The SNS signing certificate could not be read, so authenticity is unknown. | 5xx, so SNS retries |

- **Deduplicate by `Message.MessageId`.** SNS delivers at least once, and a retry keeps the id and the original `PublishedAt`. The verifier has no replay window, because a delivery policy or a dead-letter queue redrive can deliver an event long after it was published.
- **Handle a null `Notification` with 2xx.** SES publishes a plain-text test message when you add the topic as a destination, and a retry cannot change a body that is not an event record. `Message.Body` has the signed text. The verifier logs a warning with the message id. Identity feedback notifications (`notificationType` instead of `eventType`) are not event records and arrive this way too: use a configuration set event destination instead.
- **Never log `Message.Body`.** It contains recipient addresses. The verifier never logs or exposes the confirmation token or subscribe URL.
- **Network use.** The verifier reads the certificate over HTTPS from the SNS host of the topic's region, follows no redirect, and caches it in the process. Allow outbound HTTPS to `sns.<region>.amazonaws.com` (`sns.<region>.amazonaws.com.cn` in China). Each request times out after 10 seconds, because SNS waits 15 seconds for your answer.
- **`UnsubscribeConfirmation`** is verified and reported in `Message.Type`. It cannot be confirmed: `ConfirmSubscriptionAsync` throws `ArgumentException` for every type but `SubscriptionConfirmation`.

`AddHeadlessSesWebhooks` also has `IConfiguration`, `Action<SesWebhookOptions>`, and `Action<SesWebhookOptions, IServiceProvider>` overloads. `Headless.Emails.Aws` ships a generated `ConfigurationSchema.json` for the section; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

To test the endpoint without AWS, sign messages with `SesWebhookTestSigner` and make its handler the primary handler of the verifier's client. Every verification rule still runs.

```csharp
using Headless.Emails.Aws.Testing;
using Headless.Emails.Aws.Tracking;

using var signer = new SesWebhookTestSigner("arn:aws:sns:us-east-1:123456789012:ses-events");

// In the test host's service configuration, after the application's own registrations:
services
    .AddHttpClient(SesWebhookVerifier.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(signer.CreateHttpMessageHandler);

// Post these bodies to the endpoint. To test a refusal, change the text inside Message.
var bounce = signer.SignNotification("""{ "eventType": "Bounce", "mail": { "messageId": "ses-1" } }""");
var confirmation = signer.SignSubscriptionConfirmation(); // then assert signer.ConfirmationCount == 1
```

The signer's topic ARN must be one of the application's `TopicArns`. When the test host uses a fake `TimeProvider`, pass it to the signer too, because the certificate's validity period is checked against it.

### Event types

Types: `EmailTrackingNotification`, `MailDetails` (`EmailHeader`, `EmailCommonHeaders`), `SesSendEvent`, `SesDeliveryEvent`, `SesDeliveryDelayEvent` (`DelayedRecipient`), `SesOpenEvent`, `SesClickEvent`, `SesBounceEvent` (`BouncedRecipient`), `SesComplaintEvent` (`ComplainedRecipient`), `SesRejectEvent`, and `SesRenderingFailureEvent`. Constants: `EmailEventTypes`, `BounceTypes`, `BounceSubTypes`, `DelayTypes`, and `ComplaintFeedbackTypes`.

---

## Headless.Emails.Azure

The Azure Communication Services (ACS) Email provider.

### Setup

```bash
dotnet add package Headless.Emails.Azure
```

`UseAzure` has a parameterless overload that binds `Headless:Emails:Azure` (`AzureCommunicationEmailOptions.SectionPath`) for the default sender and `Headless:Emails:Azure:{name}` for named senders (without inheriting default values), plus `IConfiguration`, `Action<AzureCommunicationEmailOptions>`, and `Action<AzureCommunicationEmailOptions, IServiceProvider>` overloads for custom sections or code configuration.

`Headless.Emails.Azure` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking under `Headless:Emails:Azure`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

Configure exactly one authentication mode:

| Mode | Set | Bindable from configuration |
| --- | --- | --- |
| Connection string | `ConnectionString` | Yes |
| Access key | `Endpoint` and `AccessKey` | Yes |
| Managed identity | `Endpoint` and `TokenCredential` | No; use a delegate overload |

```csharp
using Azure.Identity;

var builder = WebApplication.CreateBuilder(args);

// Connection string, or endpoint + access key, from Headless:Emails:Azure:
builder.Services.AddHeadlessEmails(setup =>
{
    setup.UseAzure(); // binds Headless:Emails:Azure
    setup.AddNamed("alerts", i => i.UseAzure()); // binds Headless:Emails:Azure:alerts
});

// Or bind a custom section / use managed identity (needs the Azure.Identity package):
// setup.UseAzure(builder.Configuration.GetSection("AzureEmail"));
// setup.UseAzure(options =>
// {
//     options.Endpoint = new Uri("https://my-resource.communication.azure.com/");
//     options.TokenCredential = new DefaultAzureCredential();
// });
```

```json
{
  "Headless": {
    "Emails": {
      "Azure": {
        "ConnectionString": "endpoint=https://my-resource.communication.azure.com/;accesskey=<key>",
        "alerts": {
          "ConnectionString": "endpoint=https://alerts-resource.communication.azure.com/;accesskey=<key>"
        }
      }
    }
  }
}
```

**Verify:** start the host. No mode, more than one (including `ConnectionString` paired with any leftover `Endpoint`, `AccessKey`, or `TokenCredential`), or a relative, non-HTTPS, or user-info `Endpoint` fails the start with `OptionsValidationException` naming `Headless:Emails:Azure` (or `Headless:Emails:Azure:{name}` for a named sender). A bare `BuildServiceProvider()` in a test skips that check, so the misconfiguration surfaces only when `IEmailSender` is first resolved. Send one email and assert `response.Success` to prove the domain and credentials.

### Design and runtime behavior

- **Blocking send.** `SendAsync` waits until ACS reaches a terminal status. Under throttling the Azure SDK retries 429 and 5xx responses, honoring `Retry-After`, so a send can take a long time. To bound it, pass a token with a deadline (`CancellationTokenSource.CancelAfter(...)`).
- **Failures.** A rejected request, any other SDK fault, and a send that completes with a non-`Succeeded` status all return a failed response. On success, `ProviderMessageId` is the ACS operation id.
- **Limits.** ACS limits managed-domain sends to 5 per minute.
- **Display name.** ACS takes the sender as a bare address, so the sender's display name is ignored.
- **Logging.** A failure logs the HTTP status, the ACS error code, and the `x-ms-request-id`, or the terminal status and operation id. It never logs addresses.
- **Dependencies.** The package depends on `Azure.Core`, not `Azure.Identity`. Add `Azure.Identity` yourself for `DefaultAzureCredential`.

---

## Headless.Emails.Dev

Development senders that deliver nothing. `UseDevelopment` captures every email in an in-memory inbox, `IEmailCaptureStore`, so a dev inbox page or a test can read it. It can also append a plain-text copy to a file. `UseNoop` discards every email.

### Setup

```bash
dotnet add package Headless.Emails.Dev
```

```csharp
var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHeadlessEmails(setup =>
    {
        setup.UseDevelopment(); // capture only
        setup.AddNamed("audit", i => i.UseDevelopment(o =>
        {
            o.FilePath = "audit-emails.txt"; // also append a plain-text copy
            o.MaxCapturedAttachmentBytes = 256 * 1024; // keep small attachments for the .eml export
        }));
    });
    // Or discard: setup.UseNoop()
}
```

`UseDevelopment` has the usual overloads: `()`, `(string filePath)`, `(IConfiguration)`, `(Action<DevEmailOptions>)`, and `(Action<DevEmailOptions, IServiceProvider>)`. Each one is on the setup builder and on a named instance. Parameterless `UseDevelopment()` binds `Headless:Emails:Dev` (`DevEmailOptions.SectionPath`) for the default sender and `Headless:Emails:Dev:{name}` for named senders (without inheriting default values) when `IConfiguration` is registered, and uses defaults otherwise.

`Headless.Emails.Dev` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking under `Headless:Emails:Dev`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

When `FilePath` is set, each email is appended to the file:

```text
From: sender@example.com
To: recipient@example.com
Subject: Test Email
Message:

Hello World!
--------------------
```

**Verify:** resolve `IEmailCaptureStore`, send one email, and assert that `store.Query(new())` returns it with your subject. With a `FilePath`, the file ends with the message and a `--------------------` separator.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `FilePath` | `null` | File to append a plain-text copy to. `null` writes no file. The first send creates the file and its parent folders when they are missing. Must not be empty. |
| `CaptureCapacity` | `500` | Emails the store keeps before it drops the oldest. Greater than 0. All development senders share one store, which takes the largest value any of them sets. |
| `MaxCapturedAttachmentBytes` | `0` | Largest attachment whose content the store keeps. `0` keeps only the name, content type, and size. The limit applies to each attachment, and kept content stays in memory: with limit L and at most K attachments per email, it can reach `CaptureCapacity` × K × L bytes. |

An invalid value fails the start with `OptionsValidationException`.

### Read the captured emails

To read them in the dashboard, add the Dev inbox module: see [Dev inbox module](dashboards/dev-inbox-module.md).

Resolve `IEmailCaptureStore` from the container. It is registered only when a `UseDevelopment` sender is, so `GetService<IEmailCaptureStore>()` returning `null` means no development sender is in use.

```csharp
var store = app.Services.GetRequiredService<IEmailCaptureStore>();

var latest = store.Query(new EmailCaptureQuery { SenderName = "audit", Search = "invoice", Limit = 50 });
var email = store.Get(latest[0].Id);
await email!.WriteEmlAsync(response.Body, cancellationToken); // a "Download .eml" response
store.Delete(email.Id);
store.Clear();
```

- `Query` takes a query (`new()` lists everything) and returns a snapshot, newest first. `Sequence` is the order: it increases strictly with each capture, and `CapturedAt` never runs backwards against it. `Id` is unique, not ordered. `SenderName` matches exactly; the default sender's name is the empty string. `Search` matches, ignoring case, the subject, both bodies, and every address and display name. `Limit` must be positive.
- Each `CapturedEmail` carries `Id`, `Sequence`, `CapturedAt` (from the registered `TimeProvider`), `SenderName`, `From`, `To`, `Cc`, `Bcc`, `Subject`, `HtmlBody`, `TextBody`, `Attachments` (`FileName`, `ContentType`, `SizeBytes`, and `Content` when kept), `FailureError`, `TraceId` (the current `Activity`), and `CorrelationId` (from a registered `ICorrelationIdProvider`).
- The capture copies the request's recipient lists and attachment bytes, so changing the request after the send does not change it.
- `WriteEmlAsync(stream)` writes the message the SMTP and SES providers would send, with CRLF line endings and a `Bcc` header. A kept attachment becomes a part. An attachment whose content was not kept is listed in an `X-Headless-Attachment-Omitted` header. The sender, trace id, correlation id, and failure go in `X-Headless-*` headers.

To follow new emails live, for example from a server-sent events endpoint, wait on the version instead of polling the list:

```csharp
var version = store.Version;
while (!cancellationToken.IsCancellationRequested)
{
    var next = await store.WaitForChangeAsync(version, cancellationToken);
    var added = store.Query(new EmailCaptureQuery { AfterSequence = version });
    // Push `added`. A delete or clear also bumps the version and adds nothing, so re-read the list when `added` is empty.
    version = next;
}
```

### Assert on captured emails in tests

`AddHeadlessEmails` accepts one call per service collection, so a test host cannot add a second registration over the app's. Choose the development provider by environment in `Program.cs`, then run the test host in that environment:

```csharp no-compile
// Program.cs
builder.Services.AddHeadlessEmails(setup =>
{
    if (builder.Environment.IsDevelopmentOrTest())
    {
        setup.UseDevelopment(); // capture only, no file
    }
    else
    {
        setup.UseMailkit();
    }
});

// Test
public sealed class SignupTests(WebApplicationFactory<Program> factory)
    : Headless.Testing.Tests.TestBase, IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task sends_the_welcome_email()
    {
        var app = factory.WithWebHostBuilder(b => b.UseEnvironment("Test"));
        var store = app.Services.GetRequiredService<IEmailCaptureStore>();
        var before = store.Version;

        await app.CreateClient().PostAsJsonAsync("/signup", new { email = "lina@example.com" }, AbortToken);

        var email = await store.WaitForEmailAsync(
            x => x.Sequence > before && x.To.Any(a => a.EmailAddress == "lina@example.com"),
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        email.Subject.Should().Be("Welcome");
    }
}
```

`WaitForEmailAsync` in `Headless.Emails` returns the oldest matching email still in the store, including earlier captures. It leaves the email in place. Record `Version` before triggering the send to exclude earlier captures. If tests share a host, give each a unique recipient or sender name. Keep the predicate short and free of side effects. It runs outside the store lock and can see a capture more than once.

Pass a finite timeout. Zero checks one snapshot. The whole wait uses real time even when the app clock is frozen. A missing match raises `TimeoutException` and caller cancellation raises `OperationCanceledException`. Negative values (including `Timeout.InfiniteTimeSpan`) and values above 4,294,967,294 milliseconds raise `ArgumentOutOfRangeException`.

### Design and runtime behavior

- `UseDevelopment` captures the email, then appends it to `FilePath` when one is set, and returns `Succeeded(id)` with the capture id as `ProviderMessageId`. The file copy writes `MessageText` when present, else `MessageHtml`. Concurrent sends do not interleave.
- A request with no body throws `InvalidOperationException`, as the real providers do, and a file that cannot be written throws its `IOException`. Both are captured first with `FailureError` set, so the inbox shows the failed attempt.
- The store lives in memory for the life of the process. A restart empties it. A host outside `Development` and `Test` that registers `UseDevelopment` fails to start on the `Emails.Dev` [development-only rule](utilities.md#development-only-rules), so register it only in development, as the setup above does.
- `UseNoop()` discards every request and always returns `Succeeded()`. It never validates or captures the request.

---

## Headless.Emails.Mailkit

The SMTP provider, built on MailKit, with pooled connections.

### Setup

```bash
dotnet add package Headless.Emails.Mailkit
```

`UseMailkit` has a parameterless overload that binds `Headless:Emails:Mailkit` (`MailkitSmtpOptions.SectionPath`) for the default sender and `Headless:Emails:Mailkit:{name}` for named senders (without inheriting default values), plus `IConfiguration`, `Action<MailkitSmtpOptions>`, and `Action<MailkitSmtpOptions, IServiceProvider>` overloads for custom sections or code configuration.

`Headless.Emails.Mailkit` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking under `Headless:Emails:Mailkit`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

```csharp
using MailKit.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessEmails(setup =>
{
    setup.UseMailkit(); // binds Headless:Emails:Mailkit
    setup.AddNamed("marketing", i => i.UseMailkit()); // binds Headless:Emails:Mailkit:marketing
});

// Or bind a custom section / configure in code:
// setup.UseMailkit(builder.Configuration.GetSection("CustomSmtp"));
// setup.UseMailkit(options =>
// {
//     options.Server = "smtp.example.com";
//     options.Port = 587;
//     options.User = builder.Configuration["Headless:Emails:Mailkit:User"];
//     options.Password = builder.Configuration["Headless:Emails:Mailkit:Password"];
//     options.SocketOptions = SecureSocketOptions.StartTls;
// });
```

```json
{
  "Headless": {
    "Emails": {
      "Mailkit": {
        "Server": "smtp.example.com",
        "Port": 587,
        "User": "user@example.com",
        "SocketOptions": "StartTls",
        "marketing": {
          "Server": "smtp.marketing.example.com",
          "Port": 587
        }
      }
    }
  }
}
```

**Verify:** start the host. A missing `Server` or an out-of-range value fails the start with `OptionsValidationException` naming `Headless:Emails:Mailkit:Server` (or `Headless:Emails:Mailkit:{name}:Server` for a named sender). Then send one email and assert `response.Success`. A rejected credential returns a failed response and logs at `Critical` level.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `Server` | (required) | SMTP host name or IP address. |
| `Port` | `587` | `1..65535`. |
| `User`, `Password` | `null` | Set both for authenticated SMTP or leave both unset for an anonymous relay; setting only one fails startup. Keep `Password` in a secret store. |
| `SocketOptions` | `StartTls` | A MailKit `SecureSocketOptions` value: `None`, `Auto`, `StartTls`, `StartTlsWhenAvailable`, or `SslOnConnect`. |
| `Timeout` | 30 seconds | Bounds connect, authenticate, and each read or write. At least 1 ms, up to `int.MaxValue` ms. |
| `MaxPoolSize` | `10` | Connections kept in the pool. `0` keeps at most one connection; it does not turn pooling off. |
| `IdleProbeThreshold` | 30 seconds | A connection idle longer than this is probed with `NOOP` before a send. `TimeSpan.Zero` probes before every send. Must not be negative. Keep it below the server's idle timeout. Measured in real time, not on the app's `TimeProvider`. |

### Design and runtime behavior

- **Pooling.** Connections are reused across sends. Each named Mailkit sender owns its own pool.
- **Stale connections.** A connection idle longer than `IdleProbeThreshold` sends `NOOP` first, because a server can close an idle session without the client noticing. A failed probe reconnects instead of failing the send.
- **One safe retry.** If a recently used connection turns out to be closed, the send reconnects and retries once, but only when the failure came before the server accepted `MAIL FROM`. The message cannot reach the server twice. A failure after `MAIL FROM` is accepted returns a failure and is not retried.
- **Failures.** SMTP command and protocol errors, a rejected credential, a `530` authentication-required reply, and connect, TLS, or timeout faults all return a failed response. A rejected credential also logs at `Critical` level, because it is a configuration error. A connect timeout returns a failure; only cancellation of your own token throws.
- **After a failure.** The connection is closed instead of returned to the pool, and the next send connects and authenticates again.
- **Success.** `ProviderMessageId` is the SMTP server's final response. A multi-line response keeps every line, joined with `\r\n`.
- **Batch sending.** `MailkitEmailSender` implements `IBatchEmailSender` and amortizes one pooled SMTP session across all emails in a batch. If an individual message fails mid-batch, the tainted connection is disposed and remaining messages reconnect cleanly; an authentication failure fails all remaining items in the batch immediately without retrying bad credentials.

---

## Headless.Emails.Resend

The Resend REST API provider (`POST /emails` and `POST /emails/batch`), built directly on `IHttpClientFactory` with source-generated JSON and `Headless.Http.Resilience`.

### Setup

```bash
dotnet add package Headless.Emails.Resend
```

`UseResend` has a parameterless overload that binds `Headless:Emails:Resend` (`ResendEmailOptions.SectionPath`) for the default sender and `Headless:Emails:Resend:{name}` for named senders (without inheriting default values), plus `IConfiguration`, `Action<ResendEmailOptions>`, and `Action<ResendEmailOptions, IServiceProvider>` overloads with optional `configureClient` and `configureResilience` delegates.

`Headless.Emails.Resend` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking under `Headless:Emails:Resend`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessEmails(setup =>
{
    setup.UseResend(); // binds Headless:Emails:Resend
    setup.AddNamed("marketing", i => i.UseResend()); // binds Headless:Emails:Resend:marketing
});

// Or configure in code:
// setup.UseResend(options => options.ApiKey = builder.Configuration["Headless:Emails:Resend:ApiKey"]!);
```

```json
{
  "Headless": {
    "Emails": {
      "Resend": {
        "ApiKey": "<secret-in-vault-or-user-secrets>",
        "BaseUrl": "https://api.resend.com",
        "marketing": {
          "ApiKey": "<marketing-secret>"
        }
      }
    }
  }
}
```

**Verify:** start the host. A missing `ApiKey` or a non-HTTPS `BaseUrl` fails the start with `OptionsValidationException` naming `Headless:Emails:Resend` (or `Headless:Emails:Resend:{name}`). Then send one email and assert `response.Success` and `response.ProviderMessageId`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ApiKey` | (required) | Resend API bearer token. Keep in user-secrets or a key vault. |
| `BaseUrl` | `https://api.resend.com` | HTTPS base URL for the Resend REST API. |

### Design and runtime behavior

- **Single sends.** Sends `POST /emails` with `reply_to`, `headers`, `tags`, base64 `attachments` (including inline `content_id`), and `Idempotency-Key` when `SendSingleEmailRequest.IdempotencyKey` is set (max 256 characters; longer keys fail locally with `EmailFailureKind.MessageRejected`).
- **Batch sends.** Implements `IBatchEmailSender` via `POST /emails/batch`. Sends `x-batch-validation: permissive` by default (returning per-item partial success in request order) or `strict` when `SendBatchEmailRequest.ValidationMode` is `EmailBatchValidationMode.Strict`.
- **Batch limits.** Resend's batch API does not support attachments: any batch containing an attachment fails locally with `EmailFailureKind.MessageRejected` without making an HTTP call. Permissive batches over 100 emails are chunked into requests of 100 (deriving `{key}:{chunkIndex}` when `IdempotencyKey` is set); strict batches over 100 emails fail locally to preserve all-or-nothing semantics.
- **Retries and resilience.** Automatic HTTP retry is disabled by default (`OutboundEffect.Unsafe`) because sends without an `IdempotencyKey` are not idempotent. Pass `configureResilience` to opt in when every caller supplies an idempotency key.
- **Failures and logging.** Maps Resend error names (`rate_limit_exceeded`, `daily_quota_exceeded`, `monthly_quota_exceeded`, `invalid_api_key`, `service_unavailable`, `concurrent_idempotent_requests`, `invalid_idempotent_request`, `validation_error`) and HTTP status codes to `EmailFailureKind`, and surfaces `Retry-After` (or `ratelimit-reset` on `429`) in `SendSingleEmailResponse.RetryAfter`. Logs only HTTP status code and error name (or exception type), never API keys or recipient addresses.

### Webhook event tracking and verification

Resend publishes email lifecycle webhooks (`email.sent`, `email.delivered`, `email.delivery_delayed`, `email.bounced`, `email.complained`, `email.opened`, `email.clicked`, `email.failed`, `email.scheduled`, `email.suppressed`, `email.received`) signed with Standard Webhooks / Svix v1 HMAC-SHA256 (`svix-id`, `svix-timestamp`, `svix-signature`). The `Headless.Emails.Resend.Tracking` namespace provides typed event records and a zero-dependency signature verifier (`ResendWebhookVerifier`). For emails sent through Headless notifications, install [Headless.Notifications.Resend](notifications.md#headlessnotificationsresend) instead of writing an endpoint.

Pass the exact raw UTF-8 request body string (before re-serialization) to `ResendWebhookVerifier.TryVerifyAndDeserialize`, which verifies the timestamp replay window (default 5 minutes) and constant-time HMAC-SHA256 signature before parsing JSON:

```csharp
using Headless.Emails.Resend.Tracking;

// Read the raw request body and svix-* headers in your webhook endpoint.
var ok = ResendWebhookVerifier.TryVerifyAndDeserialize(
    rawBody,
    svixId,
    svixTimestamp,
    svixSignature,
    webhookSigningSecret, // whsec_...
    out var webhookEvent
);

if (!ok)
{
    return Results.Unauthorized();
}

switch (webhookEvent.EventType)
{
    case ResendWebhookEventTypes.EmailBounced:
        // Correlate with SendSingleEmailResponse.ProviderMessageId via webhookEvent.Data.EmailId
        // Inspect webhookEvent.Data.Bounce!.Type / SubType / Message
        break;

    case ResendWebhookEventTypes.EmailComplained:
    case ResendWebhookEventTypes.EmailSuppressed:
        // Suppress future sends to webhookEvent.Data.To
        break;

    case ResendWebhookEventTypes.EmailDelivered:
        break;
}
```

Use `ResendWebhookVerifier.ComputeSignature(...)` in tests to generate valid `svix-signature` headers. Types: `ResendWebhookEvent`, `ResendEmailEventData`, `ResendWebhookHeader`, `ResendWebhookAttachment`, `ResendBounceEvent`, `ResendClickEvent`, `ResendOpenEvent`, `ResendFailedEvent`, `ResendSuppressedEvent`, `ResendWebhookEventTypes`, and `ResendWebhookVerifier`.

---

## Headless.Emails.Testing

Install `Headless.Emails.Testing` in the test project. Pass one recorder to the code under test or register that instance for both interfaces in the test host. It never delivers email.

```csharp
using Headless.Emails;
using Headless.Emails.Testing;
using Microsoft.Extensions.DependencyInjection;

var sender = new RecordingEmailSender();
sender.EnqueueResponse("a@example.org", SendSingleEmailResponse.Failed("Busy", EmailFailureKind.Transient));
sender.EnqueueResponse("a@example.org", SendSingleEmailResponse.Succeeded("retry"));
services.AddSingleton<IEmailSender>(sender);
services.AddSingleton<IBatchEmailSender>(sender);
```

**Verify:** Send twice to `a@example.org`. Expect two entries in `sender.Attempts` and one in `sender.Accepted` with `Response.ProviderMessageId` equal to `"retry"`.

Each `RecordedEmailAttempt` pairs the captured `Request` with its `Response`. A batch validates all messages before recording one attempt per email in request order. The recorder copies address lists, headers, tags and attachment bytes.

Each distinct address consumes its next queued response in To, Cc, Bcc order, even after a refusal. Matching uses the exact, case-sensitive address without the display name. The first refusal decides the message outcome. Otherwise the first scripted success wins. When no script has a response left for the message, each additional send succeeds and still counts.

`await sender.WaitForAttemptAsync(a => a.Response.Success, cancellationToken)` returns the first matching past or future attempt without polling. A throwing predicate fails only that wait. Use a fresh recorder per test or call `Reset()` to cancel pending waits and clear records and scripts. Previously read snapshots stay unchanged.
