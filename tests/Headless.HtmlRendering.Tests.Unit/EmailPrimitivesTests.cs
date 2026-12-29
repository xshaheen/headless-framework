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
    [InlineData(5, "<h5 ")]
    [InlineData(6, "<h6 ")]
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
    [InlineData(7)]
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

    [Fact]
    public async Task should_render_email_font_code_inline_cascaded_direction_and_mso_button_and_pass_compatibility()
    {
        await using var renderer = new HtmlTestRenderer();

        var email = await renderer.RenderEmailAsync<PolishedEmailTemplate, TransactionalReceiptEmailModel>(
            _CreateModel(),
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            cancellationToken: AbortToken
        );

        // EmailFont emits @font-face + mso-font-alt, and only one global selector when second weight sets ApplyGlobally=false
        email.Html.Should().Contain("font-family: 'Inter';");
        email.Html.Should().Contain("mso-font-alt: 'Segoe UI';");
        email.Html.Should().Contain("src: url(https://fonts.example.com/inter-400.woff2) format('woff2');");
        email.Html.Should().Contain("src: url(https://fonts.example.com/inter-700.woff2) format('woff2');");
        email.Html.Split("* { font-family: 'Inter'").Should().HaveCount(2);

        // Clickable EmailImage wraps <img> in <a>
        email
            .Html.Should()
            .Contain(
                "<a href=\"https://example.com/orders/42\" target=\"_blank\" rel=\"noopener noreferrer\" style=\"text-decoration:none;display:inline-block;\"><img src=\"https://example.com/assets/logo.png\""
            );

        // EmailCodeInline isolates LTR by default and honors IsolateLtr=false + explicit FontSizePx
        email
            .Html.Should()
            .Contain("<code dir=\"ltr\" style=\"direction:ltr;unicode-bidi:isolate;font-family:")
            .And.Contain(">ORD-2026-0042</code>");
        email
            .Html.Should()
            .Contain(
                "<code style=\"font-family:ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, &#x27;Liberation Mono&#x27;, &#x27;Courier New&#x27;, monospace;font-size:13px;"
            );

        // EmailSection Dir="ltr" inside an Arabic document cascades LTR to nested heading, text, column, and key-value row
        email.Html.Should().Contain("padding:12px 20px;direction:ltr;text-align:left;");
        email.Html.Should().Contain("<h5 dir=\"ltr\"");
        email
            .Html.Should()
            .Contain(
                "<td dir=\"ltr\" align=\"left\" valign=\"top\" width=\"50%\" style=\"padding:6px 10px;background-color:#ffffff;vertical-align:top;direction:ltr;text-align:left;width:50%;\">"
            );
        email.Html.Should().Contain("direction:ltr;text-align:left;\">Left cell</p>");
        email
            .Html.Should()
            .Contain("direction:ltr;text-align:left;\">Order ID</td>")
            .And.Contain("direction:ltr;text-align:right;\">ORD-2026-0042</td>");

        // EmailButton emits Outlook MSO padding guards, full width, border, and asymmetric margin
        email.Html.Should().Contain("margin:12px 0 20px 0;");
        email.Html.Should().Contain("width:100%;box-sizing:border-box;text-align:center;");
        email.Html.Should().Contain("border:1px solid #0f766e;");
        email.Html.Should().Contain("mso-padding-alt:0px;");
        email.Html.Should().Contain("mso-font-width:");
        email.Html.Should().Contain("mso-text-raise:21pt");
        email.Html.Should().Contain("mso-text-raise:10.5pt;");

        // EmailDivider honors thickness and border style; EmailLink honors Target=_self (no rel) and FontWeight
        email.Html.Should().Contain("border-top:2px dashed #e5e7eb;");
        email
            .Html.Should()
            .Contain("target=\"_self\" style=\"color:#2563eb;text-decoration:underline;font-weight:600;\"");

        // Plain-text derivation strips EmailFont <style> and MSO button comments cleanly
        email.PlainText.Should().NotContain("@font-face").And.NotContain("\u200A").And.NotContain("\u200B");
        email.PlainText.Should().Contain("ORD-2026-0042");
        email.PlainText.Should().Contain("عرض الإيصال (https://example.com/orders/42)");

        EmailCompatibilityValidator.AssertCompatible(email.Html, failOnWarnings: true);
    }

    [Fact]
    public async Task should_reject_invalid_parameters_in_email_font_and_enhanced_primitives()
    {
        await using var renderer = new HtmlTestRenderer();

        var badFontName = () =>
            renderer
                .RenderAsync<EmailFont>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailFont.FontFamily)] = "Inter';}</style><script>",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badFontName
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailFont.FontFamily));

        var badFontUrl = () =>
            renderer
                .RenderAsync<EmailFont>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailFont.FontFamily)] = "Inter",
                        [nameof(EmailFont.WebFontUrl)] = "javascript:alert(1)",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badFontUrl
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailFont.WebFontUrl));

        var badFontFormat = () =>
            renderer
                .RenderAsync<EmailFont>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailFont.FontFamily)] = "Inter",
                        [nameof(EmailFont.WebFontUrl)] = "https://fonts.example.com/inter.woff2",
                        [nameof(EmailFont.WebFontFormat)] = "exe",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badFontFormat
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailFont.WebFontFormat));

        var badCodeInline = () =>
            renderer
                .RenderAsync<EmailCodeInline>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailCodeInline.Text)] = "abc",
                        [nameof(EmailCodeInline.FontSizePx)] = 0,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badCodeInline
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailCodeInline.FontSizePx));

        var badDivider = () =>
            renderer
                .RenderAsync<EmailDivider>(
                    new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(EmailDivider.Style)] = "double" },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badDivider
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailDivider.Style));

        var badLinkTarget = () =>
            renderer
                .RenderAsync<EmailLink>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailLink.Href)] = "https://example.com",
                        [nameof(EmailLink.Target)] = "_evil",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badLinkTarget
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailLink.Target));

        var badLineHeight = () =>
            renderer
                .RenderAsync<EmailText>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailText.Text)] = "Hi",
                        [nameof(EmailText.LineHeight)] = 0d,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badLineHeight
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailText.LineHeight));

        var badImageHref = () =>
            renderer
                .RenderAsync<EmailImage>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailImage.Src)] = "https://example.com/logo.png",
                        [nameof(EmailImage.Alt)] = "Logo",
                        [nameof(EmailImage.Href)] = "javascript:alert(1)",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badImageHref
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailImage.Href));

        var badImageMargin = () =>
            renderer
                .RenderAsync<EmailImage>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailImage.Src)] = "https://example.com/logo.png",
                        [nameof(EmailImage.Alt)] = "Logo",
                        [nameof(EmailImage.VerticalMarginPx)] = -4,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badImageMargin
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailImage.VerticalMarginPx));

        var badFontWeight = () =>
            renderer
                .RenderAsync<EmailFont>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailFont.FontFamily)] = "Inter",
                        [nameof(EmailFont.FontWeight)] = "/*",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badFontWeight
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailFont.FontWeight));

        var badButtonPadding = () =>
            renderer
                .RenderAsync<EmailButton>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailButton.Href)] = "https://example.com",
                        [nameof(EmailButton.Text)] = "Go",
                        [nameof(EmailButton.PaddingHorizontalPx)] = 201,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badButtonPadding
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailButton.PaddingHorizontalPx));
    }

    [Fact]
    public async Task should_emit_html_dir_auto_without_invalid_css_direction_or_forced_alignment()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<EmailText>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailText.Dir)] = "auto",
                [nameof(EmailText.Text)] = "مرحباً",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("<p dir=\"auto\"");
        html.Should().NotContain("direction:auto").And.NotContain("text-align:left");
    }

    [Theory]
    [InlineData("#ffffff /*")]
    [InlineData("#ffffff */")]
    [InlineData("#ffffff\\")]
    [InlineData("12mm\f")]
    [InlineData("#ffffff\0")]
    [InlineData("Arial'")]
    [InlineData("Arial\"")]
    public async Task should_reject_css_comments_backslashes_control_chars_and_unbalanced_quotes_in_css_values(
        string unsafeValue
    )
    {
        await using var renderer = new HtmlTestRenderer();

        var act = () =>
            renderer
                .RenderAsync<EmailText>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailText.Color)] = unsafeValue,
                        [nameof(EmailText.Text)] = "Hi",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>().Where(ex => ex.ParamName == nameof(EmailText.Color));
    }

    [Theory]
    [InlineData("Inter /* comment")]
    [InlineData("Inter */")]
    public async Task should_reject_css_comment_delimiters_in_email_font_family_name(string unsafeFont)
    {
        await using var renderer = new HtmlTestRenderer();

        var act = () =>
            renderer
                .RenderAsync<EmailFont>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailFont.FontFamily)] = unsafeFont,
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>().Where(ex => ex.ParamName == nameof(EmailFont.FontFamily));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(100)]
    [InlineData(200)]
    public async Task should_keep_mso_font_width_strictly_below_500_percent_for_multiples_of_ten(
        int paddingHorizontalPx
    )
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<EmailButton>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailButton.Href)] = "https://example.com",
                [nameof(EmailButton.Text)] = "Open",
                [nameof(EmailButton.PaddingHorizontalPx)] = paddingHorizontalPx,
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("mso-font-width:").And.NotContain("mso-font-width:500%");
    }

    [Fact]
    public async Task should_omit_forced_alignment_on_email_key_value_row_when_dir_is_auto()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<EmailKeyValueRow>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailKeyValueRow.Dir)] = "auto",
                [nameof(EmailKeyValueRow.Label)] = "الإجمالي",
                [nameof(EmailKeyValueRow.Value)] = "100",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("<td dir=\"auto\"");
        html.Should().NotContain("align=\"left\"").And.NotContain("align=\"right\"");
        html.Should().NotContain("text-align:left").And.NotContain("text-align:right");
        html.Should().NotContain("direction:auto");
    }

    [Fact]
    public async Task should_emit_css_alignment_and_block_margins_for_email_image_and_validate_email_button_align()
    {
        await using var renderer = new HtmlTestRenderer();

        var leftImage = await renderer.RenderAsync<EmailImage>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailImage.Src)] = "https://example.com/logo.png",
                [nameof(EmailImage.Alt)] = "Logo",
                [nameof(EmailImage.WidthPx)] = 120,
                [nameof(EmailImage.Align)] = "left",
            },
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );
        leftImage.Should().Contain("style=\"padding:0;text-align:left;\"");
        leftImage.Should().Contain("margin:0 auto 0 0;");

        var centerImage = await renderer.RenderAsync<EmailImage>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailImage.Src)] = "https://example.com/logo.png",
                [nameof(EmailImage.Alt)] = "Logo",
                [nameof(EmailImage.WidthPx)] = 120,
                [nameof(EmailImage.Align)] = "center",
            },
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );
        centerImage.Should().Contain("style=\"padding:0;text-align:center;\"");
        centerImage.Should().Contain("margin:0 auto;");

        var rightImage = await renderer.RenderAsync<EmailImage>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailImage.Src)] = "https://example.com/logo.png",
                [nameof(EmailImage.Alt)] = "Logo",
                [nameof(EmailImage.WidthPx)] = 120,
                [nameof(EmailImage.Align)] = "right",
            },
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );
        rightImage.Should().Contain("style=\"padding:0;text-align:right;\"");
        rightImage.Should().Contain("margin:0 0 0 auto;");

        var rtlButton = await renderer.RenderAsync<EmailButton>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(EmailButton.Href)] = "https://example.com",
                [nameof(EmailButton.Text)] = "Go",
                [nameof(EmailButton.Align)] = "left",
            },
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );
        rtlButton.Should().Contain("style=\"padding:0;direction:rtl;text-align:left;\"");

        var invalidFullWidthAlign = () =>
            renderer
                .RenderAsync<EmailButton>(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [nameof(EmailButton.Href)] = "https://example.com",
                        [nameof(EmailButton.Text)] = "Go",
                        [nameof(EmailButton.FullWidth)] = true,
                        [nameof(EmailButton.Align)] = "bogus",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await invalidFullWidthAlign
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailButton.Align));
    }
}
