// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;
using Headless.HtmlRendering.Testing;
using Headless.Testing.Tests;
using Tests.Templates;

namespace Tests;

public sealed class EmailPrimitivesTests : TestBase
{
    private static TransactionalReceiptEmailModel _CreateModel(EmailLayoutTheme? theme = null) =>
        new()
        {
            Title = "تأكيد الطلب",
            Preheader = "إيصال طلبك رقم ORD-2026-0042",
            LogoUrl = "https://example.com/assets/logo.png",
            LogoAlt = "Acme",
            RecipientName = "أحمد",
            OrderNumber = "ORD-2026-0042",
            VerificationCode = "849201",
            Subtotal = 1200m,
            Total = 1368.5m,
            ReceiptUrl = "https://example.com/orders/42",
            SupportEmail = "support@example.com",
            Theme = theme,
        };

    [Fact]
    public async Task should_render_all_transactional_email_primitives_in_rtl_and_ltr_and_pass_compatibility()
    {
        await using var renderer = new HtmlTestRenderer();
        var theme = new EmailLayoutTheme
        {
            AccentColor = "#0f766e",
            BorderColor = "#cbd5e1",
            BackgroundColor = "#f1f5f9",
        };

        var rtlEmail = await renderer.RenderEmailAsync<
            TransactionalReceiptEmailTemplate,
            TransactionalReceiptEmailModel
        >(
            _CreateModel(theme),
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            cancellationToken: AbortToken
        );

        rtlEmail.Html.Should().Contain("<h1 dir=\"rtl\"");
        rtlEmail
            .Html.Should()
            .Contain("<img src=\"https://example.com/assets/logo.png\" alt=\"Acme\" width=\"120\" height=\"32\"");
        rtlEmail.Html.Should().Contain("valign=\"middle\"").And.Contain("vertical-align:middle;");
        rtlEmail.Html.Should().Contain("color:#6b7280;");
        // Key-value rows: RTL puts label on right with 45% width and divider, value on left wrapped in ValueLtr span
        rtlEmail
            .Html.Should()
            .Contain("align=\"right\" valign=\"top\" width=\"45%\" style=\"padding:10px 14px;")
            .And.Contain("border-bottom:1px solid #cbd5e1;width:45%;\">المجموع الفرعي</td>");
        rtlEmail
            .Html.Should()
            .Contain(
                "text-align:left;border-bottom:1px solid #cbd5e1;\"><span dir=\"ltr\" style=\"direction:ltr;unicode-bidi:isolate;\">1,200.00</span></td>"
            );
        // Emphasized final row has font-weight:700 and ShowDivider=false (no border-bottom)
        rtlEmail
            .Html.Should()
            .Contain("font-weight:700;direction:rtl;text-align:right;width:45%;\">الإجمالي</td>")
            .And.Contain(
                "font-weight:700;direction:rtl;text-align:left;\"><span dir=\"ltr\" style=\"direction:ltr;unicode-bidi:isolate;\">1,368.50</span></td>"
            );
        // Code block isolates OTP payload as LTR monospace
        rtlEmail.Html.Should().Contain("direction:ltr;unicode-bidi:isolate;font-family:ui-monospace");
        rtlEmail.Html.Should().Contain("849201");
        rtlEmail.Html.Should().Contain("color:#0f766e;text-decoration:underline;");
        rtlEmail.Html.Should().Contain("border:1px solid #cbd5e1;");

        rtlEmail.PlainText.Should().NotContain("إيصال طلبك رقم ORD-2026-0042");
        rtlEmail.PlainText.Should().Contain("تأكيد الطلب");
        rtlEmail.PlainText.Should().Contain("مرحباً أحمد");
        rtlEmail.PlainText.Should().Contain("رقم الطلب\n\nORD-2026-0042");
        rtlEmail.PlainText.Should().Contain("المجموع الفرعي\n1,200.00");
        rtlEmail.PlainText.Should().Contain("الإجمالي\n1,368.50");
        rtlEmail.PlainText.Should().Contain("رمز التأكيد\n\n849201");
        rtlEmail.PlainText.Should().Contain("عرض الإيصال (https://example.com/orders/42)");
        rtlEmail.PlainText.Should().Contain("support@example.com");

        EmailCompatibilityValidator.AssertCompatible(rtlEmail.Html, failOnWarnings: true);

        var ltrEmail = await renderer.RenderEmailAsync<
            TransactionalReceiptEmailTemplate,
            TransactionalReceiptEmailModel
        >(
            _CreateModel() with
            {
                Title = "Order Confirmed",
                RecipientName = "Alex",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            cancellationToken: AbortToken
        );

        ltrEmail.Html.Should().Contain("lang=\"en-US\"").And.Contain("dir=\"ltr\"");
        ltrEmail.Html.Should().Contain("<h1 dir=\"ltr\"");
        // LTR flips key-value alignment: label left, value right
        ltrEmail.Html.Should().Contain("direction:ltr;text-align:left;width:45%;\">Total</td>");
        ltrEmail
            .Html.Should()
            .Contain(
                "font-weight:700;direction:ltr;text-align:right;\"><span dir=\"ltr\" style=\"direction:ltr;unicode-bidi:isolate;\">1,368.50</span></td>"
            );
        EmailCompatibilityValidator.AssertCompatible(ltrEmail.Html, failOnWarnings: true);
    }

    [Theory]
    [InlineData(1, "<h1 ")]
    [InlineData(2, "<h2 ")]
    [InlineData(3, "<h3 ")]
    [InlineData(4, "<h4 ")]
    public async Task should_render_expected_heading_tag_for_valid_levels(int level, string expectedTag)
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<EmailHeading>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailHeading.Level)] = level,
                [nameof(EmailHeading.Text)] = "Section Title",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain(expectedTag).And.Contain("Section Title");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task should_reject_out_of_range_heading_level(int invalidLevel)
    {
        await using var renderer = new HtmlTestRenderer();

        var act = () =>
            renderer
                .RenderAsync<EmailHeading>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailHeading.Level)] = invalidLevel,
                        [nameof(EmailHeading.Text)] = "Bad",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await act.Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailHeading.Level));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("data:image/svg+xml,<svg/>")]
    [InlineData("https://example.com/a.png\r\n")]
    public async Task should_reject_unsafe_image_src_in_email_image(string unsafeSrc)
    {
        await using var renderer = new HtmlTestRenderer();

        var act = () =>
            renderer
                .RenderAsync<EmailImage>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailImage.Src)] = unsafeSrc,
                        [nameof(EmailImage.Alt)] = "Logo",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>().Where(ex => ex.ParamName == nameof(EmailImage.Src));
    }

    [Fact]
    public async Task should_allow_decorative_empty_alt_and_reject_null_alt_in_email_image()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<EmailImage>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailImage.Src)] = "cid:logo-1",
                [nameof(EmailImage.Alt)] = string.Empty,
                [nameof(EmailImage.BorderRadiusPx)] = 8,
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("src=\"cid:logo-1\"").And.Contain("alt=\"\"").And.Contain("border-radius:8px;");

        var nullAlt = () =>
            renderer
                .RenderAsync<EmailImage>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailImage.Src)] = "https://example.com/a.png",
                        [nameof(EmailImage.Alt)] = null,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await nullAlt.Should().ThrowAsync<ArgumentNullException>().Where(ex => ex.ParamName == nameof(EmailImage.Alt));
    }

    [Fact]
    public async Task should_reject_unsafe_href_in_email_link_and_invalid_vertical_align_in_email_column()
    {
        await using var renderer = new HtmlTestRenderer();

        var badLink = () =>
            renderer
                .RenderAsync<EmailLink>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailLink.Href)] = "javascript:void(0)",
                        [nameof(EmailLink.Text)] = "Click",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badLink.Should().ThrowAsync<ArgumentException>().Where(ex => ex.ParamName == nameof(EmailLink.Href));

        var badColumn = () =>
            renderer
                .RenderAsync<EmailColumn>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailColumn.VerticalAlign)] = "baseline",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badColumn
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailColumn.VerticalAlign));
    }

    [Fact]
    public async Task should_reject_css_injection_in_email_section_and_negative_spacing_in_code_block()
    {
        await using var renderer = new HtmlTestRenderer();

        var badSection = () =>
            renderer
                .RenderAsync<EmailSection>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailSection.BackgroundColor)] = "#fff;background:url(x)",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badSection
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailSection.BackgroundColor));

        var badCodeBlock = () =>
            renderer
                .RenderAsync<EmailCodeBlock>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailCodeBlock.Code)] = "123456",
                        [nameof(EmailCodeBlock.LetterSpacingPx)] = -1,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badCodeBlock
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailCodeBlock.LetterSpacingPx));
    }
}
