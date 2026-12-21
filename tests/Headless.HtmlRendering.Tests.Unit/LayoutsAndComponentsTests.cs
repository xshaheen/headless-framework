// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.HtmlRendering;
using Headless.HtmlRendering.Testing;
using Headless.Testing.Tests;
using Tests.Templates;

namespace Tests;

public sealed class LayoutsAndComponentsTests : TestBase
{
    [Fact]
    public async Task should_omit_lang_attribute_for_invariant_culture_in_html_document_layout()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<ParameterlessDocTemplate>(
            HtmlRenderOptions.ForCulture(CultureInfo.InvariantCulture),
            AbortToken
        );

        html.Should().Contain("<html dir=\"ltr\">");
        html.Should().NotContain("lang=\"\"");
    }

    [Theory]
    [InlineData(PrintPageSize.A4, PrintOrientation.Portrait, null, "size: A4 portrait;")]
    [InlineData(PrintPageSize.A4, PrintOrientation.Landscape, null, "size: A4 landscape;")]
    [InlineData(PrintPageSize.Letter, PrintOrientation.Portrait, null, "size: letter portrait;")]
    [InlineData(PrintPageSize.Legal, PrintOrientation.Landscape, null, "size: legal landscape;")]
    [InlineData(PrintPageSize.Thermal80mm, PrintOrientation.Portrait, null, "size: 80mm auto;")]
    [InlineData(PrintPageSize.A4, PrintOrientation.Portrait, "105mm 148mm", "size: 105mm 148mm;")]
    public async Task should_emit_expected_page_size_css_in_print_document_layout(
        PrintPageSize pageSize,
        PrintOrientation orientation,
        string? customPageSize,
        string expectedCss
    )
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
            new InvoicePrintModel
            {
                Title = "Receipt",
                InvoiceNumber = "INV-1",
                CustomerName = "Alex",
                PhoneNumber = "+15551234",
                Lines = [new("Item", 10m)],
                PageSize = pageSize,
                Orientation = orientation,
                CustomPageSize = customPageSize,
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain($"@page {{ {expectedCss}");
        html.Should().Contain("thead { display: table-header-group; }");
        html.Should().Contain("break-inside: avoid;");
        html.Should().Contain(".no-print { display: none !important; }");
        html.Should().Contain("<bdi dir=\"ltr\">INV-1</bdi>");
    }

    [Fact]
    public async Task should_render_rtl_and_ltr_email_document_layout_with_mso_preheader_and_button()
    {
        await using var renderer = new HtmlTestRenderer();

        var arModel = new WelcomeEmailModel
        {
            Title = "أهلاً بك",
            Preheader = "تفاصيل حسابك الجديد",
            RecipientName = "منى",
            AccountCode = "ACC-007",
            Balance = 2500.75m,
            ActionUrl = "https://example.com/activate",
            ActionText = "تفعيل الحساب",
        };

        var arHtml = await renderer.RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            arModel,
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );

        arHtml.Should().Contain("lang=\"ar-EG\"").And.Contain("dir=\"rtl\"");
        arHtml.Should().Contain("align=\"right\"");
        arHtml.Should().Contain("direction:rtl;text-align:right;");
        arHtml.Should().Contain("<!--[if mso]>");
        arHtml.Should().Contain("تفاصيل حسابك الجديد");
        arHtml.Should().Contain("<span dir=\"ltr\" style=\"direction:ltr;unicode-bidi:isolate;\">ACC-007</span>");
        arHtml.Should().Contain("href=\"https://example.com/activate\"");

        var enModel = arModel with
        {
            Title = "Welcome",
            Preheader = "Your account is ready",
            RecipientName = "Mona",
            ActionText = "Activate account",
            Theme = new EmailLayoutTheme { MaxWidthPx = 640, BackgroundColor = "#eef2ff" },
        };

        var enHtml = await renderer.RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            enModel,
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        enHtml.Should().Contain("lang=\"en-US\"").And.Contain("dir=\"ltr\"");
        enHtml.Should().Contain("align=\"left\"");
        enHtml.Should().Contain("direction:ltr;text-align:left;");
        enHtml.Should().Contain("max-width:640px");
        enHtml.Should().Contain("background-color:#eef2ff");
    }

    [Fact]
    public async Task should_cascade_email_theme_accent_and_border_colors_to_button_and_divider()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            new WelcomeEmailModel
            {
                Title = "Welcome",
                Preheader = "Ready",
                RecipientName = "Mona",
                AccountCode = "ACC-1",
                Balance = 100m,
                ActionUrl = "https://example.com/go",
                ActionText = "Go",
                Theme = new EmailLayoutTheme { AccentColor = "#0f766e", BorderColor = "#cbd5e1" },
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("background-color:#0f766e;");
        html.Should().Contain("border-top:1px solid #cbd5e1;");
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("  javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("https://example.com/\r\ninjected")]
    [InlineData("https://example.com/trailing\n")]
    public async Task should_reject_unsafe_href_in_email_button(string unsafeHref)
    {
        await using var renderer = new HtmlTestRenderer();

        var act = () =>
            renderer
                .RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
                    new WelcomeEmailModel
                    {
                        Title = "Welcome",
                        Preheader = "Ready",
                        RecipientName = "Mona",
                        AccountCode = "ACC-1",
                        Balance = 100m,
                        ActionUrl = unsafeHref,
                        ActionText = "Go",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>().Where(ex => ex.ParamName == nameof(EmailButton.Href));
    }

    [Theory]
    [InlineData("mailto:support@example.com")]
    [InlineData("tel:+201001234567")]
    [InlineData("#section-1")]
    public async Task should_allow_safe_href_schemes_in_email_button(string safeHref)
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            new WelcomeEmailModel
            {
                Title = "Welcome",
                Preheader = "Ready",
                RecipientName = "Mona",
                AccountCode = "ACC-1",
                Balance = 100m,
                ActionUrl = safeHref,
                ActionText = "Contact",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("href=\"");
    }

    [Fact]
    public async Task should_reject_style_breakout_and_css_injection_in_print_document_layout()
    {
        await using var renderer = new HtmlTestRenderer();

        var baseModel = new InvoicePrintModel
        {
            Title = "Invoice",
            InvoiceNumber = "INV-1",
            CustomerName = "Alex",
            PhoneNumber = "+15551234",
            Lines = [],
        };

        var badCustomCss = () =>
            renderer
                .RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
                    baseModel with
                    {
                        CustomCss = "body {} </style><script>alert(1)</script><style>",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badCustomCss
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(PrintDocumentLayout.CustomCss));

        var badMargin = () =>
            renderer
                .RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
                    baseModel with
                    {
                        Margin = "10mm; } body { background: url(https://evil.invalid); }",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badMargin
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(PrintDocumentLayout.Margin));

        var badFont = () =>
            renderer
                .RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
                    baseModel with
                    {
                        FontFamily = "Arial;}</style><script>alert(1)</script>",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badFont
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(PrintDocumentLayout.FontFamily));

        var badDir = () =>
            renderer
                .RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
                    baseModel with
                    {
                        Dir = "rtl;background:url(x)",
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badDir
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(PrintDocumentLayout.Dir));
    }

    [Fact]
    public async Task should_reject_css_injection_and_invalid_pixel_bounds_in_email_theme()
    {
        await using var renderer = new HtmlTestRenderer();

        var baseModel = new WelcomeEmailModel
        {
            Title = "Welcome",
            Preheader = "Ready",
            RecipientName = "Mona",
            AccountCode = "ACC-1",
            Balance = 100m,
            ActionUrl = "https://example.com/go",
            ActionText = "Go",
        };

        var badColor = () =>
            renderer
                .RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
                    baseModel with
                    {
                        Theme = new EmailLayoutTheme
                        {
                            BackgroundColor = "#fff;background-image:url(https://attacker.invalid/p)",
                        },
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badColor
            .Should()
            .ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == nameof(EmailLayoutTheme.BackgroundColor));

        var badWidth = () =>
            renderer
                .RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
                    baseModel with
                    {
                        Theme = new EmailLayoutTheme { MaxWidthPx = 0 },
                    },
                    HtmlRenderOptions.ForCulture("en-US"),
                    AbortToken
                )
                .AsTask();
        await badWidth
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .Where(ex => ex.ParamName == nameof(EmailLayoutTheme.MaxWidthPx));
    }
}
