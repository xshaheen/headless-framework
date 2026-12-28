// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Communication.Email;

namespace Headless.Emails.Azure;

/// <summary>
/// Pure mapping from the provider-agnostic <see cref="SendSingleEmailRequest"/> to an Azure
/// Communication Services <see cref="EmailMessage"/>.
/// </summary>
/// <remarks>
/// Extracted as a side-effect-free static so the bulk of provider logic is unit-testable without
/// exercising the ACS long-running send operation. ACS accepts a bare string sender address
/// (<c>senderAddress</c>), so <see cref="EmailRequestAddress.DisplayName"/> on the sender is not honored.
/// </remarks>
internal static class AzureCommunicationEmailMessageMapper
{
    public static EmailMessage ToEmailMessage(SendSingleEmailRequest request)
    {
        var content = new EmailContent(request.Subject)
        {
            PlainText = string.IsNullOrWhiteSpace(request.MessageText) ? null : request.MessageText,
            Html = string.IsNullOrWhiteSpace(request.MessageHtml) ? null : request.MessageHtml,
        };

        var recipients = new EmailRecipients(request.Destination.ToAddresses.Select(_ToEmailAddress).ToList());

        foreach (var cc in request.Destination.CcAddresses)
        {
            recipients.CC.Add(_ToEmailAddress(cc));
        }

        foreach (var bcc in request.Destination.BccAddresses)
        {
            recipients.BCC.Add(_ToEmailAddress(bcc));
        }

        // ACS senderAddress is a bare string; the sender's display name is not carried.
        var message = new EmailMessage(request.From.EmailAddress, recipients, content);

        foreach (var replyTo in request.ReplyTo)
        {
            message.ReplyTo.Add(_ToEmailAddress(replyTo));
        }

        foreach (var (name, value) in request.Headers)
        {
            message.Headers[name] = value;
        }

        foreach (var attachment in request.Attachments)
        {
            var contentType = attachment.ContentType is { Length: > 0 } explicitType
                ? explicitType
                : EmailAttachmentContentType.Resolve(attachment.Name);

            var emailAttachment = new EmailAttachment(
                attachment.Name,
                contentType,
                BinaryData.FromBytes(attachment.File)
            );

            if (EmailAttachmentContentId.Normalize(attachment.ContentId) is { } contentId)
            {
                emailAttachment.ContentId = contentId;
            }

            message.Attachments.Add(emailAttachment);
        }

        return message;
    }

    private static EmailAddress _ToEmailAddress(EmailRequestAddress address)
    {
        return new EmailAddress(address.EmailAddress, address.DisplayName);
    }
}
