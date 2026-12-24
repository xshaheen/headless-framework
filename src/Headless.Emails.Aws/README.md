# Headless.Emails.Aws

AWS SES (Simple Email Service) v2 implementation of the email sending abstraction.

## Why use this package

Provides email sending via AWS SES v2 using the unified `IEmailSender` abstraction, ideal for production deployments on AWS. It also verifies the bounce, complaint, and delivery events that SES publishes to your HTTPS endpoint through an Amazon SNS topic.

## Install

```bash
dotnet add package Headless.Emails.Aws
```

## Receive SES events

Set the SNS topic's `SignatureVersion` attribute to `2`, list the topic under `Headless:Emails:AwsSesWebhook:TopicArns`, then verify each posted body:

```csharp
builder.Services.AddHeadlessSesWebhooks();

app.MapPost("/webhooks/ses", async (HttpRequest request, SesWebhookVerifier verifier, CancellationToken ct) =>
{
    using var reader = new StreamReader(request.Body);
    var result = await verifier.VerifyAsync(await reader.ReadToEndAsync(ct), ct);

    if (!result.IsVerified)
    {
        return Results.StatusCode(result.Status is SesWebhookStatus.CertificateUnavailable ? 503 : 403);
    }

    if (result.Message.Type is SesWebhookMessageType.SubscriptionConfirmation)
    {
        return Results.StatusCode(await verifier.ConfirmSubscriptionAsync(result.Message, ct) ? 200 : 503);
    }

    // Handle result.Message.Notification; it is null when the message is not an SES event.
    return Results.Ok();
}).AllowAnonymous();
```

The guide covers the AWS setup, deduplication, and testing without AWS.

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Email guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/emails.md#headlessemailsaws)
