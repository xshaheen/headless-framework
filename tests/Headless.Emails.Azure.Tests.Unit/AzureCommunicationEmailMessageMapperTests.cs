// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Azure;

namespace Tests;

public sealed class AzureCommunicationEmailMessageMapperTests
{
    [Fact]
    public void should_map_sender_subject_and_single_recipient()
    {
        // given
        var request = new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("sender@example.com", "Sender Name"),
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "Hello",
            MessageHtml = "<p>Hi</p>",
        };

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.SenderAddress.Should().Be("sender@example.com");
        message.Content.Subject.Should().Be("Hello");
        message.Recipients.To.Should().ContainSingle();
        message.Recipients.To[0].Address.Should().Be("to@example.com");
    }

    [Fact]
    public void should_map_to_cc_and_bcc_preserving_display_names()
    {
        // given
        var request = new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("sender@example.com"),
            Destination = new EmailRequestDestination
            {
                ToAddresses = [new EmailRequestAddress("to@example.com", "To Person")],
                CcAddresses = [new EmailRequestAddress("cc@example.com", "Cc Person")],
                BccAddresses = [new EmailRequestAddress("bcc@example.com", "Bcc Person")],
            },
            Subject = "Subject",
            MessageText = "body",
        };

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Recipients.To.Should().ContainSingle();
        message.Recipients.To[0].Address.Should().Be("to@example.com");
        message.Recipients.To[0].DisplayName.Should().Be("To Person");

        message.Recipients.CC.Should().ContainSingle();
        message.Recipients.CC[0].Address.Should().Be("cc@example.com");
        message.Recipients.CC[0].DisplayName.Should().Be("Cc Person");

        message.Recipients.BCC.Should().ContainSingle();
        message.Recipients.BCC[0].Address.Should().Be("bcc@example.com");
        message.Recipients.BCC[0].DisplayName.Should().Be("Bcc Person");
    }

    [Fact]
    public void should_map_both_html_and_text_when_both_set()
    {
        // given
        var request = _RequestWithBody(html: "<p>Html</p>", text: "Text");

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Content.Html.Should().Be("<p>Html</p>");
        message.Content.PlainText.Should().Be("Text");
    }

    [Fact]
    public void should_leave_plaintext_null_when_only_html_set()
    {
        // given
        var request = _RequestWithBody(html: "<p>Html</p>", text: null);

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Content.Html.Should().Be("<p>Html</p>");
        message.Content.PlainText.Should().BeNull();
    }

    [Fact]
    public void should_leave_html_null_when_only_text_set()
    {
        // given
        var request = _RequestWithBody(html: null, text: "Text");

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Content.PlainText.Should().Be("Text");
        message.Content.Html.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_normalize_whitespace_only_bodies_to_null(string blank)
    {
        var htmlOnly = AzureCommunicationEmailMessageMapper.ToEmailMessage(
            _RequestWithBody(html: "<p>Hi</p>", text: blank)
        );
        htmlOnly.Content.Html.Should().Be("<p>Hi</p>");
        htmlOnly.Content.PlainText.Should().BeNull();

        var textOnly = AzureCommunicationEmailMessageMapper.ToEmailMessage(_RequestWithBody(html: blank, text: "Hi"));
        textOnly.Content.PlainText.Should().Be("Hi");
        textOnly.Content.Html.Should().BeNull();
    }

    [Fact]
    public void should_derive_known_attachment_content_type_and_round_trip_bytes()
    {
        // given
        var bytes = Encoding.UTF8.GetBytes("pdf-bytes");
        var request = _RequestWithAttachment("report.pdf", bytes);

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Attachments.Should().ContainSingle();
        message.Attachments[0].Name.Should().Be("report.pdf");
        message.Attachments[0].ContentType.Should().Be("application/pdf");
        message.Attachments[0].Content.ToArray().Should().Equal(bytes);
    }

    [Fact]
    public void should_fall_back_to_octet_stream_for_unknown_attachment_extension()
    {
        // given
        var request = _RequestWithAttachment("data.zzz", [1, 2, 3]);

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.Attachments[0].ContentType.Should().Be("application/octet-stream");
    }

    [Fact]
    public void should_map_reply_to_headers_explicit_content_type_and_inline_content_id()
    {
        // given
        var request = new SendSingleEmailRequest
        {
            From = "sender@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            ReplyTo =
            [
                new EmailRequestAddress("reply1@example.com", "Support"),
                new EmailRequestAddress("reply2@example.com"),
            ],
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["List-Unsubscribe"] = "<mailto:unsub@example.com>",
                ["X-Custom"] = "value-1",
            },
            Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["category"] = "transactional" },
            IdempotencyKey = "idem-azure-1",
            Subject = "Inline CID",
            MessageHtml = "<img src=\"cid:logo\" />",
            Attachments =
            [
                new EmailRequestAttachment
                {
                    Name = "logo.bin",
                    File = new byte[] { 1, 2, 3 },
                    ContentType = "image/png",
                    ContentId = "<logo>",
                },
                new EmailRequestAttachment { Name = "doc.pdf", File = new byte[] { 4, 5, 6 } },
            ],
        };

        // when
        var message = AzureCommunicationEmailMessageMapper.ToEmailMessage(request);

        // then
        message.ReplyTo.Should().HaveCount(2);
        message.ReplyTo[0].Address.Should().Be("reply1@example.com");
        message.ReplyTo[0].DisplayName.Should().Be("Support");
        message.ReplyTo[1].Address.Should().Be("reply2@example.com");

        message
            .Headers.Should()
            .Contain(new KeyValuePair<string, string>("List-Unsubscribe", "<mailto:unsub@example.com>"));
        message.Headers.Should().Contain(new KeyValuePair<string, string>("X-Custom", "value-1"));

        message.Attachments.Should().HaveCount(2);
        message.Attachments[0].ContentType.Should().Be("image/png");
        message.Attachments[0].ContentId.Should().Be("logo");
        message.Attachments[1].ContentType.Should().Be("application/pdf");
        message.Attachments[1].ContentId.Should().BeNull();
    }

    private static SendSingleEmailRequest _RequestWithBody(string? html, string? text)
    {
        return new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("sender@example.com"),
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "Subject",
            MessageHtml = html,
            MessageText = text,
        };
    }

    private static SendSingleEmailRequest _RequestWithAttachment(string name, byte[] file)
    {
        return new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("sender@example.com"),
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "Subject",
            MessageText = "body",
            Attachments = [new EmailRequestAttachment { Name = name, File = file }],
        };
    }
}
