---
domain: SMS
packages: Sms.Abstractions, Sms, Sms.Aws, Sms.Cequens, Sms.Connekio, Sms.Dev, Sms.Infobip, Sms.Testing, Sms.Twilio, Sms.VictoryLink, Sms.Vodafone
---

# SMS

> Provider-agnostic SMS sending through `ISmsSender` and `IBulkSmsSender`, with international providers (Twilio, AWS SNS, Infobip), MENA providers (Cequens, Connekio, VictoryLink, Vodafone Egypt), and development senders.

## Orientation

Install `Headless.Sms.Abstractions` and one provider package. Each provider package brings `Headless.Sms`, which owns `AddHeadlessSms`.

- **Development and tests:** `Headless.Sms.Dev`. `UseDevelopment()` captures each message in an in-memory inbox (`ISmsCaptureStore`), and optionally a file. `UseNoop()` discards it.
- **International:** `Headless.Sms.Twilio`, `Headless.Sms.Aws` (AWS SNS), `Headless.Sms.Infobip`.
- **MENA:** `Headless.Sms.Cequens`, `Headless.Sms.Connekio`, `Headless.Sms.VictoryLink`, `Headless.Sms.Vodafone`.

Register every sender in one `AddHeadlessSms` call: an optional **default** sender, chosen by a `Use*` call on the setup builder, plus any number of **named** senders added with `setup.AddNamed(name, i => i.Use…())`. Inject `ISmsSender` for one recipient, or `IBulkSmsSender` for many where the provider supports it. Resolve a named sender with `[FromKeyedServices("name")] ISmsSender` or `ISmsSenderProvider.GetSender("name")`.

```csharp
builder.Services.AddHeadlessSms(setup =>
{
    if (builder.Environment.IsDevelopment())
    {
        setup.UseDevelopment("sms-log.txt");
    }
    else
    {
        setup.UseTwilio();
    }
});
```

**Verify:** start the host. Missing or invalid provider options fail the start with `OptionsValidationException`. Under `RunHeadlessAsync`, `dotnet MyApp.dll check` prints `check failed: ...` and exits 1 for the same mistake. Validation proves the options are present, not that the credentials work: send one message to a test number and assert `response.Success`. A rejected credential returns a failed response, with `FailureKind` set to `AuthFailure` where the provider reports it.

## Agent Rules

- Call `AddHeadlessSms` once per service collection. A second call, or more than one default `Use*` call in the delegate, throws `InvalidOperationException` at registration. Zero defaults is allowed: the unkeyed `ISmsSender` is then not registered, and the host resolves senders by name only.
- The `Use*` calls are `UseTwilio`, `UseAwsSns`, `UseInfobip`, `UseCequens`, `UseConnekio`, `UseVictoryLink`, `UseVodafone`, `UseDevelopment`, and `UseNoop`. Each one is available on the setup builder (default) and on each named instance.
- Give each named sender a non-blank name that is unique in the call (ordinal comparison), and exactly one provider. A blank name throws `ArgumentException`. A duplicate name, or zero or several providers in one named instance, throws `InvalidOperationException`.
- Resolve a named sender with `ISmsSenderProvider.GetSender(name)`, which throws `InvalidOperationException` for an unregistered name, or `GetSenderOrNull(name)`, which returns `null`. Both throw `ArgumentException` for a blank name. To validate a name from outside input, check `ISmsSenderProvider.RegisteredNames` first. `ISmsSenderProvider` never returns the default sender, and `RegisteredNames` does not list it.
- Use `UseDevelopment` for an inbox and `UseNoop` to discard SMS. To test refusals and retries, inject [RecordingSmsSender](#headlesssmstesting) directly.
- Read development captures through `ISmsCaptureStore`. Use `WaitForSmsAsync` for one matching message and `WaitForChangeAsync` for a live feed. Avoid polling `Query` or parsing the file.
- Address one recipient with `SendSingleSmsRequest.Destination` and the body with `Text`. The request has no `To` or `Message` property. `SmsRequestDestination` takes the country calling code (`Code`) and the local number (`Number`) as separate values.
- Check `response.Success` after every send. The build warns about a response that nothing reads ([`HF3001`](diagnostics.md#hf3001)). A provider or transport failure returns a failed `SendSingleSmsResponse`. Only cancellation and argument validation (a null request, a null destination, empty text) throw. The response has `Success` and `FailureError`, not `IsSuccess` or `ErrorMessage`.
- Never retry an `Unknown` failure automatically: a timeout or reset after sending is `Unknown`, because the provider may have delivered the message, and a retry can send it twice. A `Transient` failure means the request never left the process, so a retry is safe.
- Handle `SmsFailureKind.Unknown` and a `default` branch whenever you `switch` on `SmsFailureKind`. The enum can gain members in a minor version.
- Never retry a `Configuration` failure. The provider refused the sender or account setup (a sender the account does not own, an empty Messaging Service, a redaction option the account lacks), so every retry fails the same way. Alert an operator, and treat it as permanent like `InvalidRecipient` and `AuthFailure`.
- Twilio and AWS SNS do not support bulk sends. Resolving `IBulkSmsSender` for them fails, so loop `SendAsync` instead. For a bulk-capable named sender, resolve `[FromKeyedServices("name")] IBulkSmsSender`.
- HTTP providers never retry a send automatically, because a retried POST can deliver the message twice. Pass `configureResilience` to opt back in only when the provider deduplicates by an idempotency key.
- Use the exact option names. Twilio: `Sid`, `AuthToken` (or `ApiKeySid` + `ApiKeySecret`), and `From` or `MessagingServiceSid` (not `AccountSid` or `PhoneNumber`). Infobip: `BasePath` and `Sender` (not `BaseUrl` or `SenderName`). Vodafone: `AccountId`, `Password`, and `SecureHash` (not OAuth client credentials).
- Call SMS only through `ISmsSender`. Do not call a provider SDK, such as the Twilio REST client or AWS SNS, from application code.

---

## Core Concepts

### Default and named senders

```csharp
builder.Services.AddHeadlessSms(setup =>
{
    setup.UseTwilio(); // default (optional), binds Headless:Sms:Twilio
    setup.AddNamed("otp", i => i.UseCequens()); // keyed "otp", binds Headless:Sms:Cequens:otp
    setup.AddNamed("marketing", i => i.UseInfobip()); // keyed "marketing", binds Headless:Sms:Infobip:marketing
});
```

Every SMS provider package ships a generated `ConfigurationSchema.json` for `appsettings.json` completion and typo checking under `Headless:Sms:{Provider}` (`*Options.SectionPath`), with strict validation for named `Headless:Sms:{Provider}:{name}` sub-sections; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). Parameterless `Use*()` overloads bind those canonical sections on both default and named builders (named instances read only their own sub-section and never inherit default values), while `IConfiguration` and delegate overloads remain available for custom sections or code configuration.

- The default resolves as the unkeyed `ISmsSender`, and as the unkeyed `IBulkSmsSender` when the provider supports bulk. Every sender is a singleton.
- A named sender resolves as a keyed `ISmsSender` under its name, and through `ISmsSenderProvider`. A bulk-capable named sender also registers a keyed `IBulkSmsSender` that forwards to the same instance.
- Each named sender owns its options (validated at startup per name), its `HttpClient` and resilience pipeline, and its backend state: the Twilio client, the SNS client, or the Cequens token cache. The same provider can back two names with different options, and no named sender reads the default's options.
- A setup that throws leaves the service collection unchanged.

### Message model

```csharp
var request = new SendSingleSmsRequest
{
    MessageId = "optional-id", // optional, provider-specific use
    Destination = new SmsRequestDestination(20, "1234567890"), // Code = country calling code
    Text = "Your OTP is 123456",
    Properties = null, // optional, provider-specific metadata
};
```

`SmsRequestDestination(int Code, string Number).ToString()` returns `"{Code}{Number}"` with no plus sign. `ToString(hasPlusPrefix: true)` returns `"+{Code}{Number}"`.

For several recipients, `SendBulkSmsRequest` has `Destinations` (a list), `Text`, and optional `MessageId` and `Properties`. Send it with `IBulkSmsSender.SendBulkAsync`.

### Result model

`SendSingleSmsResponse` has these properties:

- `Success`.
- `FailureError`: non-null when `Success` is `false`. The compiler knows this after `if (!response.Success)`.
- `ProviderMessageId`: the backend's id on success when it returns one (the Twilio SID, the SNS message id, or the Infobip bulk id), otherwise `null`.
- `FailureKind`: an `SmsFailureKind` value. `None` on success. On failure, one of `Unknown`, `Transient`, `RateLimited`, `InvalidRecipient`, `AuthFailure`, `OutOfCredit`, or `Configuration`.
- `FailureCode`: the provider's own error code, or `null` when it gave none. Twilio sets its error number (`21211`, the same value its status callback reports), AWS SNS its error code, Infobip the HTTP error code or the message status name, and VictoryLink its documented response code. Cequens, Connekio, Vodafone, and Dev never set it. Store or report this value instead of `FailureError`, which can repeat the number the provider rejected.

`FailureKind` is `Transient` only for a failure before the request left the process: a connection, name-resolution, or TLS error, a refused or unreachable socket, an open circuit, or a rate-limiter rejection. Any other transport fault is `Unknown`. A provider sets a finer kind only from its own documented signals ([Choosing a Provider](#choosing-a-provider) lists them) and never guesses from a generic HTTP status.

Build responses in a test double with `SendSingleSmsResponse.Succeeded(providerMessageId)`, `Failed(reason, kind, failureCode)` (a blank reason throws), or `FromException(exception, kind, failureCode)`.

`IBulkSmsSender.SendBulkAsync` returns a `SendBulkSmsResponse`: one `SmsRecipientResult` (`Destination` and a `SendSingleSmsResponse`) per recipient in `Results`, plus `AllSucceeded`, `AnySucceeded`, and an optional `ProviderBatchId`. Infobip reports each recipient separately. Cequens, Connekio, VictoryLink, and Vodafone report one batch status, applied to every recipient. In a test double, build one with `SendBulkSmsResponse.FromResults(...)` or `FromAggregate(destinations, response)`.

### Retry safety

SMS sends are not idempotent: resending after a failure can deliver the same message twice. Every HTTP provider (Cequens, Connekio, Infobip, Twilio, VictoryLink, Vodafone) builds its `HttpClient` pipeline with no automatic retry for POST, PUT, PATCH, DELETE, or CONNECT, which covers every send. The rule holds in a host that adds a resilience handler to every client, such as `AddHeadless()` service defaults: the provider removes that handler from its own client, in either registration order.

To opt back in, pass `configureResilience` to the `Use*` call. It runs after the defaults. Do it only when the provider deduplicates by an idempotency key for your account.

Each HTTP provider's client is named `Headless:{Provider}Sms` for the default sender and `Headless:{Provider}Sms:{name}` for a named sender: `Headless:CequensSms`, `Headless:ConnekioSms`, `Headless:InfobipSms`, `Headless:TwilioSms`, `Headless:VictoryLinkSms`, and `Headless:VodafoneSms`. `configureClient` takes only an `Action<HttpClient>`. To add a proxy or a `DelegatingHandler`, configure the named client: `services.AddHttpClient("Headless:TwilioSms").ConfigurePrimaryHttpMessageHandler(...)`. The client's HTTP logs use the category `System.Net.Http.HttpClient.{client name}`.

## Choosing a Provider

| Provider | Region | Credentials | Bulk | Price cap | `FailureKind` beyond `Transient` and `Unknown` |
| --- | --- | --- | --- | --- | --- |
| Twilio | Global | `Sid` + `AuthToken` or `ApiKeySid`/`ApiKeySecret` | No | No | `AuthFailure`, `InvalidRecipient`, `Configuration`, `RateLimited`, `Transient` (5xx and pre-send faults) |
| AWS SNS | Global | AWS credential chain | No | `MaxPrice` | `AuthFailure`, `RateLimited`, `InvalidRecipient` (opted out), `Transient` (SNS internal error and pre-send faults) |
| Infobip | Global | `ApiKey`, account `BasePath` | Yes, per-recipient results | No | `InvalidRecipient` (undeliverable, expired, rejected) |
| Cequens | MENA | `ApiKey`, `UserName` (token fetched for you) | Yes | No | `AuthFailure`, `RateLimited` (token endpoint 429) |
| Connekio | MENA | `UserName`, `Password`, `AccountId` | Yes | No | `AuthFailure` (HTTP 401) |
| VictoryLink | Middle East | `UserName`, `Password` | Yes | No | `OutOfCredit`, `RateLimited`, `InvalidRecipient`, `Configuration` |
| Vodafone | Egypt | `AccountId`, `Password`, `SecureHash` | Yes | No | None |
| Dev | None | None | Yes | No | None (file I/O errors return `Unknown`) |

---

## Headless.Sms.Abstractions

The `ISmsSender` and `IBulkSmsSender` contracts, the request and response types, and `ISmsSenderProvider`.

### Setup

```bash
dotnet add package Headless.Sms.Abstractions
```

```csharp
public sealed class OtpService(ISmsSender smsSender)
{
    public async Task SendOtpAsync(string phoneNumber, string code, CancellationToken ct)
    {
        var request = new SendSingleSmsRequest
        {
            Destination = new SmsRequestDestination(20, phoneNumber), // 20 = Egypt calling code
            Text = $"Your verification code is: {code}",
        };

        var response = await smsSender.SendAsync(request, ct);

        if (!response.Success)
        {
            throw new InvalidOperationException($"SMS failed: {response.FailureError}");
        }
    }
}
```

**Verify:** in a test, register `UseDevelopment()`, call your code, and assert that `response.Success` is `true` and `ISmsCaptureStore.Query(new())` returns a message with the text.

### Design and runtime behavior

- `ISmsSender.SendAsync(SendSingleSmsRequest, CancellationToken)` returns `ValueTask<SendSingleSmsResponse>`.
- `IBulkSmsSender.SendBulkAsync(SendBulkSmsRequest, CancellationToken)` returns `ValueTask<SendBulkSmsResponse>`.
- `ISmsSenderProvider` has `GetSender(name)`, `GetSenderOrNull(name)`, and `RegisteredNames` (`IReadOnlySet<string>`).

---

## Headless.Sms

The registration entry point, `AddHeadlessSms`. Each provider package references it.

### Setup

```bash
dotnet add package Headless.Sms
```

```csharp
builder.Services.AddHeadlessSms(setup =>
{
    setup.UseNoop(); // default (optional)
    setup.AddNamed("otp", i => i.UseNoop()); // keyed "otp"
});

var otp = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
```

**Verify:** a registration mistake throws from `AddHeadlessSms`, before the host builds. In a test, assert that `ISmsSenderProvider.RegisteredNames` contains each named sender.

### Design and runtime behavior

- `AddHeadlessSms(Action<HeadlessSmsSetupBuilder>)` registers `ISmsSenderProvider`, then the default sender when one is configured, then each named sender.
- `HeadlessSmsSetupBuilder` carries no shared options. Each provider binds its own options in its `Use*` call.
- `SmsFailureKinds.FromException(exception)` returns the `SmsFailureKind` the providers use for a caught exception. Use it in your own `ISmsSender` implementation to classify failures the same way.

---

## Headless.Sms.Aws

The AWS SNS provider. One recipient per send; no bulk sender.

### Setup

```bash
dotnet add package Headless.Sms.Aws
```

`UseAwsSns` has a convention overload `UseAwsSns(AWSOptions? awsOptions = null)` that binds `Headless:Sms:Aws` (`AwsSnsSmsOptions.SectionPath`) for the default sender and `Headless:Sms:Aws:{name}` for named senders (without inheriting default values), plus `IConfiguration`, `Action<AwsSnsSmsOptions>`, and `Action<AwsSnsSmsOptions, IServiceProvider>` overloads with optional `AWSOptions`. Without `AWSOptions`, the AWS SDK's default configuration and credential chain apply. `Headless.Sms.Aws` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Aws`.

```csharp
var builder = WebApplication.CreateBuilder(args);
var awsOptions = builder.Configuration.GetAWSOptions();

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseAwsSns(awsOptions); // binds Headless:Sms:Aws
    setup.AddNamed("sns", i => i.UseAwsSns(awsOptions)); // binds Headless:Sms:Aws:sns
});

// Or bind a custom section / configure in code:
// setup.UseAwsSns(builder.Configuration.GetSection("Sms:Aws"), awsOptions);
// setup.UseAwsSns(options => { options.SenderId = "MyApp"; options.MaxPrice = 0.05m; }, awsOptions);
```

```json
{
  "Headless": {
    "Sms": {
      "Aws": {
        "SenderId": "MyApp",
        "MaxPrice": null,
        "sns": {
          "SenderId": "MyAppAlerts"
        }
      }
    }
  },
  "AWS": {
    "Region": "us-east-1"
  }
}
```

**Verify:** an empty `SenderId` or a negative `MaxPrice` fails the start with `OptionsValidationException`. Send one message and assert `response.Success`. A rejected credential returns `FailureKind.AuthFailure`.

### Configuration

| Option | Required | Notes |
| --- | --- | --- |
| `SenderId` | Yes | Alphanumeric sender ID shown to recipients. Country support varies. |
| `MaxPrice` | No | Maximum USD price per message. SNS rejects a send that would cost more. At least 0. |

### Design and runtime behavior

- **Failure kinds.** An authorization or security error returns `AuthFailure`, throttling returns `RateLimited`, an opted-out number returns `InvalidRecipient`, and an SNS internal error returns `Transient`.
- **Success.** `ProviderMessageId` is the SNS message id.
- **Client.** The default sender registers `IAmazonSimpleNotificationService` only if none is registered yet, so a client you register first wins. A named sender builds its own keyed client, from the `AWSOptions` you pass, else the `AWSOptions` in DI, else the `AWS` configuration section, else the SDK defaults.

---

## Headless.Sms.Cequens

The Cequens provider, with single and bulk sends.

### Setup

```bash
dotnet add package Headless.Sms.Cequens
```

Every HTTP provider exposes a parameterless `Use*()` overload that binds its canonical `Headless:Sms:{Provider}` (`*Options.SectionPath`) section for default senders and `Headless:Sms:{Provider}:{name}` for named senders (without inheriting default values), plus `IConfiguration`, `Action<TOptions>`, and `Action<TOptions, IServiceProvider>` overloads with optional `configureClient` (`Action<HttpClient>`) and `configureResilience` (`Action<HttpStandardResilienceOptions>`). `Headless.Sms.Cequens` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Cequens` (`CequensSmsOptions.SectionPath`).

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseCequens(); // binds Headless:Sms:Cequens
    setup.AddNamed("otp", i => i.UseCequens()); // binds Headless:Sms:Cequens:otp
});

// Or bind a custom section / configure in code:
// setup.UseCequens(builder.Configuration.GetSection("Sms:Cequens"));
// setup.UseCequens(options =>
// {
//     options.ApiKey = builder.Configuration["Headless:Sms:Cequens:ApiKey"]!;
//     options.UserName = "your-username";
//     options.SenderName = "MyApp";
// });
```

```json
{
  "Headless": {
    "Sms": {
      "Cequens": {
        "ApiKey": "your-api-key",
        "UserName": "your-username",
        "SenderName": "MyApp"
      }
    }
  }
}
```

**Verify:** a missing required option or a non-HTTPS endpoint fails the start with `OptionsValidationException`. Send one message and assert `response.Success`. A rejected API key returns `FailureKind.AuthFailure`.

### Configuration

| Option | Required | Default | Notes |
| --- | --- | --- | --- |
| `ApiKey` | Yes | | Used to fetch the access token. |
| `UserName` | Yes | | Cequens account user name. |
| `SenderName` | Yes | | Sender name shown to recipients. |
| `SingleSmsEndpoint` | No | `https://apis.cequens.com/sms/v1/messages` | HTTPS only. |
| `TokenEndpoint` | No | `https://apis.cequens.com/auth/v1/tokens` | HTTPS only. |
| `Token` | No | `null` | A pre-issued token. When set, the sender skips sign-in. |

### Design and runtime behavior

- **Token.** The sender fetches a token and refreshes it automatically. Each sender instance, default or named, keeps its own token. When `Token` is set, the sender uses it directly without calling `TokenEndpoint` and does not retry a `401`. For dynamic tokens, a `401` or `403` from `TokenEndpoint`, an empty token response, or a `401` on the send returns `FailureKind.AuthFailure`; a `429` from `TokenEndpoint` returns `RateLimited`; pre-send transport faults return `Transient`; and other `TokenEndpoint` errors return `Unknown`.
- **Other failures.** Any other error response returns `Unknown`, with the response body in `FailureError`.
- **Bulk.** A bulk send applies the one batch status to every recipient.

---

## Headless.Sms.Connekio

The Connekio provider, with single and bulk sends.

### Setup

```bash
dotnet add package Headless.Sms.Connekio
```

`UseConnekio()` binds `Headless:Sms:Connekio` (`ConnekioSmsOptions.SectionPath`) for default senders and `Headless:Sms:Connekio:{name}` for named senders. `Headless.Sms.Connekio` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Connekio`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseConnekio(); // binds Headless:Sms:Connekio
    setup.AddNamed("marketing", i => i.UseConnekio()); // binds Headless:Sms:Connekio:marketing
});
```

```json
{
  "Headless": {
    "Sms": {
      "Connekio": {
        "UserName": "your-username",
        "Password": "your-password",
        "AccountId": "your-account-id",
        "Sender": "MyApp"
      }
    }
  }
}
```

**Verify:** a missing required option or a non-HTTPS endpoint fails the start with `OptionsValidationException`. Send one message and assert `response.Success`.

### Configuration

| Option | Required | Default | Notes |
| --- | --- | --- | --- |
| `UserName` | Yes | | Account user name. |
| `Password` | Yes | | Account password. |
| `AccountId` | Yes | | Account identifier. |
| `Sender` | Yes | | Sender name shown to recipients. |
| `SingleSmsEndpoint` | No | `https://api.connekio.com/sms/single` | Used by `SendAsync`. HTTPS only. |
| `BatchSmsEndpoint` | No | `https://api.connekio.com/sms/batch` | Used by `SendBulkAsync`. HTTPS only. |

### Design and runtime behavior

- **Failure kinds.** HTTP `401` returns `FailureKind.AuthFailure`; other error responses return `Unknown` with the response body in `FailureError`.
- A bulk send applies the one batch status to every recipient.

---

## Headless.Sms.Dev

Development senders that deliver nothing. `UseDevelopment` captures every message in an in-memory inbox, `ISmsCaptureStore`, so a dev inbox page or a test can read it. It can also append a plain-text copy to a file. `UseNoop` discards every message.

### Setup

```bash
dotnet add package Headless.Sms.Dev
```

```csharp
var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHeadlessSms(setup =>
    {
        setup.UseDevelopment(); // capture only
        setup.AddNamed("otp", i => i.UseDevelopment("otp-sms.txt")); // also append a plain-text copy
    });
    // Or discard: setup.UseNoop()
}
```

`UseDevelopment` has the usual overloads: `()`, `(string filePath)`, `(IConfiguration)`, `(Action<DevSmsOptions>)`, and `(Action<DevSmsOptions, IServiceProvider>)`. Each one is on the setup builder and on a named instance, and registers the sender as both `ISmsSender` and `IBulkSmsSender`. Parameterless `UseDevelopment()` binds `Headless:Sms:Dev` (`DevSmsOptions.SectionPath`) for the default sender and `Headless:Sms:Dev:{name}` for named senders (without inheriting default values) when `IConfiguration` is registered, and uses defaults otherwise. `Headless.Sms.Dev` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Dev`.

**Verify:** resolve `ISmsCaptureStore`, send one message, and assert that `store.Query(new())` returns it with your text. With a file path, the file contains the destination and the text.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `FilePath` | `null` | File to append a plain-text copy to. `null` writes no file. The first send creates the file and its parent folders when they are missing. Must not be empty. |
| `CaptureCapacity` | `500` | Messages the store keeps before it drops the oldest. Greater than 0. All development senders share one store, which takes the largest value any of them sets. |

An invalid value fails the start with `OptionsValidationException`.

### Read the captured messages

To read them in the dashboard, add the Dev inbox module: see [Dev inbox module](dashboards/dev-inbox-module.md).

Resolve `ISmsCaptureStore` from the container. It is registered only when a `UseDevelopment` sender is, so `GetService<ISmsCaptureStore>()` returning `null` means no development sender is in use.

```csharp
var store = app.Services.GetRequiredService<ISmsCaptureStore>();

var otp = store.Query(new SmsCaptureQuery { SenderName = "otp", Search = "code", Limit = 50 });
var parts = otp[0].Segmentation.SegmentCount;
store.Delete(otp[0].Id);
store.Clear();
```

- `Query` takes a query (`new()` lists everything) and returns a snapshot, newest first. `Sequence` is the order: it increases strictly with each capture, and `CapturedAt` never runs backwards against it. `Id` is unique, not ordered. `SenderName` matches exactly; the default sender's name is the empty string. `Search` matches the text and message id ignoring case, and the `+`-prefixed recipient numbers. `Limit` must be positive.
- Each `CapturedSms` carries `Id`, `Sequence`, `CapturedAt` (from the registered `TimeProvider`), `SenderName`, `Destinations`, `IsBulk`, `Text`, `Segmentation`, `MessageId`, a copy of `Properties`, `FailureError`, `TraceId` (the current `Activity`), and `CorrelationId` (from a registered `ICorrelationIdProvider`).
- A bulk send is captured once, with every recipient in `Destinations` and `IsBulk` set.
- `Segmentation` is `SmsSegmentation.Measure(text)`: `Gsm7` when every character is in the GSM 03.38 alphabet (160 characters in one part, 153 per part when split, `€ [ ] { } ^ ~ | \` and form feed counting as two), else `Ucs2` (70 in one part, 67 per part). You can call `SmsSegmentation.Measure` in application code too, for example to warn before a send that costs several parts.

To follow new messages live, wait on the version instead of polling the list: call `store.WaitForChangeAsync(version, cancellationToken)`, then `store.Query(new SmsCaptureQuery { AfterSequence = version })`, and keep the returned version. A delete or clear also bumps the version and adds nothing.

### Assert on captured SMS messages in tests

`AddHeadlessSms` accepts one call per service collection, so a test host cannot add a second registration over the app's. Choose the development provider by environment in `Program.cs`, then run the test host in that environment:

```csharp no-compile
// Program.cs
builder.Services.AddHeadlessSms(setup =>
{
    if (builder.Environment.IsDevelopmentOrTest())
    {
        setup.UseDevelopment(); // ISmsSender and IBulkSmsSender, capture only
    }
    else
    {
        setup.UseTwilio();
    }
});

// Test
public sealed class SignupTests(WebApplicationFactory<Program> factory)
    : Headless.Testing.Tests.TestBase, IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task sends_the_otp()
    {
        var app = factory.WithWebHostBuilder(b => b.UseEnvironment("Test"));
        var store = app.Services.GetRequiredService<ISmsCaptureStore>();
        var before = store.Version;

        await app.CreateClient().PostAsJsonAsync("/otp", new { phone = "+201001234567" }, AbortToken);

        var sms = await store.WaitForSmsAsync(
            x => x.Sequence > before && x.Destinations.Any(d => d.ToString(hasPlusPrefix: true) == "+201001234567"),
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        sms.Text.Should().Contain("code");
    }
}
```

`WaitForSmsAsync` in `Headless.Sms` returns the oldest matching message still in the store, including earlier captures. It leaves the message in place. Record `Version` before triggering the send to exclude earlier captures. If tests share a host, give each a unique recipient or sender name. Keep the predicate short and free of side effects. It runs outside the store lock and can see a capture more than once.

Pass a finite timeout. Zero checks one snapshot. The whole wait uses real time even when the app clock is frozen. A missing match raises `TimeoutException` and caller cancellation raises `OperationCanceledException`. Negative values (including `Timeout.InfiniteTimeSpan`) and values above 4,294,967,294 milliseconds raise `ArgumentOutOfRangeException`.

### Design and runtime behavior

- `UseDevelopment` captures each message, appends it to `FilePath` when one is set, and returns `Succeeded(id)` with the capture id as `ProviderMessageId`. A file that cannot be written returns `Failed` with the I/O error, and the capture records it in `FailureError`.
- Both senders implement `ISmsSender` and `IBulkSmsSender`, and both validate the request: a null destination or empty text throws, and nothing is captured.
- The store lives in memory for the life of the process. A restart empties it. A host outside `Development` and `Test` that registers `UseDevelopment` fails to start on the `Sms.Dev` [development-only rule](utilities.md#development-only-rules), so register it only in development.
- `UseNoop()` discards every message, captures nothing, and returns `Succeeded()`.

---

## Headless.Sms.Infobip

The Infobip provider, with single and bulk sends and per-recipient results.

### Setup

```bash
dotnet add package Headless.Sms.Infobip
```

`UseInfobip()` binds `Headless:Sms:Infobip` (`InfobipSmsOptions.SectionPath`) for default senders and `Headless:Sms:Infobip:{name}` for named senders. `Headless.Sms.Infobip` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Infobip`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseInfobip(); // binds Headless:Sms:Infobip
    setup.AddNamed("marketing", i => i.UseInfobip()); // binds Headless:Sms:Infobip:marketing
});
```

```json
{
  "Headless": {
    "Sms": {
      "Infobip": {
        "ApiKey": "your-api-key",
        "BasePath": "https://XXXXXXXX.api.infobip.com",
        "Sender": "MyApp"
      }
    }
  }
}
```

**Verify:** a missing option or a non-HTTPS `BasePath` fails the start with `OptionsValidationException`. Send one message and assert `response.Success`.

### Configuration

| Option | Required | Notes |
| --- | --- | --- |
| `ApiKey` | Yes | Sent in the `Authorization` header. |
| `BasePath` | Yes | The base URL Infobip assigned to your account. It differs per account. HTTPS only. |
| `Sender` | Yes | Alphanumeric or numeric sender shown to recipients. |

### Design and runtime behavior

- **Failure kinds.** A message whose status group is undeliverable, expired, or rejected returns `InvalidRecipient`.
- **Success.** A single send's `ProviderMessageId` is the Infobip bulk id. A bulk send reports each recipient's message id separately.

---

## Headless.Sms.Testing

Install `Headless.Sms.Testing` in the test project. Pass one recorder to the code under test or register that instance for both interfaces in the test host. It never delivers SMS.

```csharp
using Headless.Sms;
using Headless.Sms.Testing;
using Microsoft.Extensions.DependencyInjection;

var sender = new RecordingSmsSender();
var recipient = new SmsRequestDestination(20, "1001");
sender.EnqueueResponse(recipient, SendSingleSmsResponse.Failed("Busy", SmsFailureKind.Transient));
sender.EnqueueResponse(recipient, SendSingleSmsResponse.Succeeded("retry"));
services.AddSingleton<ISmsSender>(sender);
services.AddSingleton<IBulkSmsSender>(sender);
```

**Verify:** Send twice to `recipient`. Expect two entries in `sender.Attempts` and one in `sender.Accepted` with `Response.ProviderMessageId` equal to `"retry"`.

Single and bulk sends share a queue per dial code and local number. Each bulk destination consumes one response in request order, including repeated destinations. Unscripted and exhausted queues yield success and every send still counts. Each `RecordedSmsAttempt` pairs a single-recipient `Request` with its `Response`. The recorder copies the properties dictionary but retains references to its values.

`await sender.WaitForAttemptAsync(a => a.Response.Success, cancellationToken)` returns the first matching past or future attempt without polling. A throwing predicate fails only that wait. Use a fresh recorder per test or call `Reset()` to cancel pending waits and clear records and scripts. Previously read snapshots stay unchanged.

---

## Headless.Sms.Twilio

The Twilio provider. One recipient per send; no bulk sender.

### Setup

```bash
dotnet add package Headless.Sms.Twilio
```

`UseTwilio()` binds `Headless:Sms:Twilio` (`TwilioSmsOptions.SectionPath`) for default senders and `Headless:Sms:Twilio:{name}` for named senders. `Headless.Sms.Twilio` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Twilio`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseTwilio(); // binds Headless:Sms:Twilio
    setup.AddNamed("marketing", i => i.UseTwilio()); // binds Headless:Sms:Twilio:marketing
});
```

```json
{
  "Headless": {
    "Sms": {
      "Twilio": {
        "Sid": "ACxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
        "AuthToken": "your-auth-token",
        "From": "+12025551234",
        "MessagingServiceSid": null,
        "StatusCallbackUrl": "https://api.example.com/webhooks/twilio/status",
        "StatusCallbackMessageIdQueryParameter": "send",
        "ValidityPeriod": "00:05:00",
        "SmartEncoded": true,
        "ContentRetention": "Discard",
        "AddressRetention": "Obfuscate"
      }
    }
  }
}
```

**Verify:** a missing `Sid`, missing credentials (`AuthToken` or `ApiKeySid` + `ApiKeySecret`), an options object with neither `From` nor `MessagingServiceSid`, an invalid `From`, `MessagingServiceSid`, `ApiKeySid`, `ValidityPeriod`, or a non-HTTPS `StatusCallbackUrl` fails the start with `OptionsValidationException`. Send one message and assert `response.Success`.

### Configuration

| Option | Required | Notes |
| --- | --- | --- |
| `Sid` | Yes | Twilio Account SID (`AC...`). |
| `AuthToken` | Conditional | Twilio auth token. Required unless `ApiKeySid` and `ApiKeySecret` are set. Also required by `ITwilioWebhookValidator` to verify `X-Twilio-Signature`. |
| `ApiKeySid` | Conditional | Twilio API Key SID (`SK` followed by 32 hex digits). Takes precedence over `AuthToken` for REST authentication when set; requires `ApiKeySecret`. |
| `ApiKeySecret` | Conditional | Secret paired with `ApiKeySid`. |
| `From` | Conditional | E.164 sender number (such as `+12025551234`) or alphanumeric sender ID (1–11 ASCII letters, digits, and internal spaces, containing at least one letter). Required when `MessagingServiceSid` is not set; omitted when `MessagingServiceSid` is set. |
| `MessagingServiceSid` | Conditional | Twilio Messaging Service SID (`MG` followed by 32 hex digits). Takes precedence over `From` when set. |
| `Region` | No | Twilio region for data residency, such as `au1` or `ie1`. Must be non-empty when set. |
| `Edge` | No | Twilio edge location, such as `sydney` or `dublin`. Must be non-empty when set. |
| `StatusCallbackUrl` | No | Absolute `https://` URL (no user info or fragment) Twilio posts delivery status callbacks to. |
| `StatusCallbackMessageIdQueryParameter` | No | Query parameter name appended to `StatusCallbackUrl` with `SendSingleSmsRequest.MessageId` when both are non-empty. Requires `StatusCallbackUrl`. For notification callbacks, use the name that [Headless.Notifications.Twilio](notifications.md#headlessnotificationstwilio) needs (default `token`). |
| `ValidityPeriod` | No | Maximum time Twilio keeps the message queued before dropping it (whole seconds between `00:00:01` and `10:00:00` / 36,000 s). |
| `SmartEncoded` | No | Replaces Unicode lookalikes with GSM-7 equivalents to avoid unintended UCS-2 splitting. |
| `ShortenUrls` | No | Enables Twilio Messaging Services link shortening. Requires `MessagingServiceSid` when `true`. |
| `ContentRetention` | No | `TwilioContentRetention` (`Retain` or `Discard`). Omitted when `null`, the default. Set `Discard` when bodies carry personal data and the account has Twilio Message Redaction (a Twilio Editions feature). Without it, Twilio rejects every send carrying the parameter with `30029`, returned as `Configuration`. |
| `AddressRetention` | No | `TwilioAddressRetention` (`Retain` or `Obfuscate`). Omitted when `null`, the default. Set `Obfuscate` to keep recipients' numbers out of Twilio's logs when the account has Message Redaction. Without it, Twilio rejects every send carrying the parameter with `30030`, returned as `Configuration`. |

### Design and runtime behavior

- **Cancellation.** The sender does not pass your token to the Twilio send call. A token already cancelled throws before the call. Cancelling during the call does not stop it.
- **Success.** `ProviderMessageId` is the Twilio message SID. A `2xx` response carrying a terminal failure status (`failed`, `undelivered`, or `canceled`) or an empty/missing SID fails with `twilio:unknown` (`Unknown`).
- **Failure classification and PII safety.** Every failure returns a code-only `FailureError` (`twilio:{code}`, `twilio:http-{status}`, `twilio:connection`, or `twilio:unknown`) and logs only that code and `FailureKind`, never Twilio's error text or HTML error bodies that can echo the destination number. Status `401`, `403`, or codes `20003`, `20005`, `20008` return `AuthFailure`; documented invalid, unreachable, unpermitted-region, landline, or opted-out recipient codes (`21211`, `21214`, `21408`, `21610`, `21612`, `21614`, `30006`) return `InvalidRecipient`; sender and account configuration codes (`21212`, `21606`, `21659`, `21660`, `21703`, `21704`, and the Message Redaction refusals `30029`, `30030`) return `Configuration`; status `429` or code `20429` returns `RateLimited`; HTTP `5xx` responses (including non-JSON edge responses captured before SDK parsing) and pre-send connection errors return `Transient`; other failures return `Unknown`.
- **Webhook verification.** `UseTwilio` registers `ITwilioWebhookValidator` (unkeyed for the default sender, keyed for each named instance). Pass the incoming request's raw query string, form parameters, and `X-Twilio-Signature` header (`TwilioWebhookValidator.SignatureHeaderName`) to `Validate(...)`. Verification reconstructs the signed URL from the configured `StatusCallbackUrl` plus the raw query string so reverse proxies and path prefixes do not break signatures. For SMS sent through Headless notifications, install [Headless.Notifications.Twilio](notifications.md#headlessnotificationstwilio) instead of calling the validator.
- **Client.** The default sender registers `ITwilioRestClient` only if none is registered yet, so a client you register first wins. A named sender builds its own keyed client from its own options.
- **HTTP transport.** Each sender's named `HttpClient` keeps the primary handler you configure for it (`services.AddHttpClient(...).ConfigurePrimaryHttpMessageHandler(...)`), before or after `UseTwilio`. The client lives as long as the app, so a `SocketsHttpHandler` with no `PooledConnectionLifetime` gets a 2-minute bound and DNS changes still take effect. A lifetime you set is kept. An `HttpClientHandler` or other handler type has no lifetime to bound, so a busy pooled connection never recycles and can keep a stale DNS address. Configure a `SocketsHttpHandler` when the Twilio endpoint can move. Redirects are always off (`AllowAutoRedirect = false`) on a `SocketsHttpHandler` or `HttpClientHandler`, because following one would resend the credentials and the send to another origin.

---

## Headless.Sms.VictoryLink

The VictoryLink provider, with single and bulk sends.

### Setup

```bash
dotnet add package Headless.Sms.VictoryLink
```

`UseVictoryLink()` binds `Headless:Sms:VictoryLink` (`VictoryLinkSmsOptions.SectionPath`) for default senders and `Headless:Sms:VictoryLink:{name}` for named senders. `Headless.Sms.VictoryLink` ships a generated `ConfigurationSchema.json` under `Headless:Sms:VictoryLink`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseVictoryLink(); // binds Headless:Sms:VictoryLink
    setup.AddNamed("otp", i => i.UseVictoryLink()); // binds Headless:Sms:VictoryLink:otp
});
```

```json
{
  "Headless": {
    "Sms": {
      "VictoryLink": {
        "UserName": "your-username",
        "Password": "your-password",
        "Sender": "MyApp"
      }
    }
  }
}
```

**Verify:** a missing required option or a non-HTTPS endpoint fails the start with `OptionsValidationException`. Send one message and assert `response.Success`.

### Configuration

| Option | Required | Default | Notes |
| --- | --- | --- | --- |
| `UserName` | Yes | | Account user name. |
| `Password` | Yes | | Account password. |
| `Sender` | Yes | | Sender name shown to recipients. |
| `Endpoint` | No | `https://smsvas.vlserv.com/VLSMSPlatformResellerAPI/NewSendingAPI/api/SMSSender/SendSMS` | HTTPS only. |

### Design and runtime behavior

- **Failure kinds.** Response code `-5` returns `OutOfCredit`, `-25` returns `RateLimited`, `-1` returns `InvalidRecipient`, `-13` returns `Configuration`, and other non-success codes return `Unknown`.
- The sender reads VictoryLink's response code to decide success. A bulk send applies the one batch status to every recipient.

---

## Headless.Sms.Vodafone

The Vodafone Egypt enterprise SMS provider (web2sms), with single and bulk sends.

### Setup

```bash
dotnet add package Headless.Sms.Vodafone
```

`UseVodafone()` binds `Headless:Sms:Vodafone` (`VodafoneSmsOptions.SectionPath`) for default senders and `Headless:Sms:Vodafone:{name}` for named senders. `Headless.Sms.Vodafone` ships a generated `ConfigurationSchema.json` under `Headless:Sms:Vodafone`.

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessSms(setup =>
{
    setup.UseVodafone(); // binds Headless:Sms:Vodafone
    setup.AddNamed("promo", i => i.UseVodafone()); // binds Headless:Sms:Vodafone:promo
});
```

```json
{
  "Headless": {
    "Sms": {
      "Vodafone": {
        "AccountId": "your-account-id",
        "Password": "your-password",
        "SecureHash": "your-secure-hash",
        "Sender": "MyApp"
      }
    }
  }
}
```

**Verify:** a missing required option or a non-HTTPS endpoint fails the start with `OptionsValidationException`. Send one message and assert `response.Success`.

### Configuration

| Option | Required | Default | Notes |
| --- | --- | --- | --- |
| `AccountId` | Yes | | Vodafone Egypt account identifier. |
| `Password` | Yes | | Account password. |
| `SecureHash` | Yes | | Shared secret issued with the account. Store it as a secret. |
| `Sender` | Yes | | Sender name shown to recipients. |
| `SendSmsEndpoint` | No | `https://e3len.vodafone.com.eg/web2sms/sms/submit/` | HTTPS only. |

### Design and runtime behavior

- Authentication uses the `SecureHash` with the account credentials. It is not an OAuth or JWT flow.
- A bulk send applies the one batch status to every recipient.
