// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Tests;

/// <summary>
/// Signs SNS messages from the field order AWS documents, written out here instead of taken from the package, so a
/// mistake in the package's own string to sign cannot pass.
/// </summary>
internal sealed class SnsMessageBuilder : IDisposable
{
    public const string TopicArn = "arn:aws:sns:us-east-1:123456789012:ses-events";
    public const string Host = "sns.us-east-1.amazonaws.com";
    public const string CertificateUrl = $"https://{Host}/SimpleNotificationService-0123456789abcdef.pem";
    public const string Token = "secret-confirmation-token";
    public const string SubscribeUrl = $"https://{Host}/?Action=ConfirmSubscription&TopicArn={TopicArn}&Token={Token}";

    private readonly RSA _key = RSA.Create(2048);

    public string CreateCertificatePem(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var request = new CertificateRequest("CN=test", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);

        return certificate.ExportCertificatePem();
    }

    public static Dictionary<string, string?> Notification(string message, string? subject = "Amazon SES Event")
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Type"] = "Notification",
            ["MessageId"] = "message-1",
            ["TopicArn"] = TopicArn,
            ["Message"] = message,
            ["Timestamp"] = "2026-01-02T03:04:05.678Z",
            ["SignatureVersion"] = "2",
            ["SigningCertURL"] = CertificateUrl,
            ["UnsubscribeURL"] = $"https://{Host}/?Action=Unsubscribe",
        };

        if (subject is not null)
        {
            fields["Subject"] = subject;
        }

        return fields;
    }

    public static Dictionary<string, string?> Confirmation(string type = "SubscriptionConfirmation")
    {
        return new(StringComparer.Ordinal)
        {
            ["Type"] = type,
            ["MessageId"] = "message-2",
            ["Token"] = Token,
            ["TopicArn"] = TopicArn,
            ["Message"] = "You have chosen to subscribe to the topic.",
            ["SubscribeURL"] = SubscribeUrl,
            ["Timestamp"] = "2026-01-02T03:04:05.678Z",
            ["SignatureVersion"] = "2",
            ["SigningCertURL"] = CertificateUrl,
        };
    }

    public string Sign(Dictionary<string, string?> fields)
    {
        string[] names = string.Equals(fields["Type"], "Notification", StringComparison.Ordinal)
            ? ["Message", "MessageId", "Subject", "Timestamp", "TopicArn", "Type"]
            : ["Message", "MessageId", "SubscribeURL", "Timestamp", "Token", "TopicArn", "Type"];

        var text = string.Concat(names.Where(fields.ContainsKey).Select(name => $"{name}\n{fields[name]}\n"));
        var algorithm = string.Equals(fields["SignatureVersion"], "1", StringComparison.Ordinal)
            ? HashAlgorithmName.SHA1
            : HashAlgorithmName.SHA256;

        fields["Signature"] = Convert.ToBase64String(
            _key.SignData(Encoding.UTF8.GetBytes(text), algorithm, RSASignaturePadding.Pkcs1)
        );

        return JsonSerializer.Serialize(fields);
    }

    public void Dispose() => _key.Dispose();
}
