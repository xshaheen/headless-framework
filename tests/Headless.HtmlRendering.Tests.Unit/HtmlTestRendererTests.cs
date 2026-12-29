// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;
using Headless.HtmlRendering.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Templates;

namespace Tests;

public sealed class HtmlTestRendererTests : TestBase
{
    [Fact]
    public void should_normalize_crlf_trailing_spaces_and_extra_blank_lines()
    {
        var raw = "\r\n  \r\n<html>   \r\n\r\n\r\n<body>Hi\t</body>  \r\n</html>\r\n\r\n";

        var normalized = HtmlSnapshotNormalizer.Normalize(raw);

        normalized.Should().Be("<html>\n\n<body>Hi\t</body>\n</html>");
    }

    [Fact]
    public void should_return_empty_string_when_normalizing_empty_input()
    {
        HtmlSnapshotNormalizer.Normalize(string.Empty).Should().BeEmpty();
    }

    [Fact]
    public void should_preserve_significant_whitespace_inside_pre_textarea_and_multiline_attributes()
    {
        const string preHtml = "<pre>line 1\r\n\r\n\r\nline 2 \r\n</pre>   \r\n\r\n\r\n<p>after</p>  ";
        HtmlSnapshotNormalizer.Normalize(preHtml).Should().Be("<pre>line 1\n\n\nline 2 \n</pre>\n\n<p>after</p>");

        const string textareaHtml = "<textarea>a\n\n\nb \n</textarea>  ";
        HtmlSnapshotNormalizer.Normalize(textareaHtml).Should().Be("<textarea>a\n\n\nb \n</textarea>");

        const string attrHtml = "<div title=\"a \n\n\nb\">Hi</div>   ";
        HtmlSnapshotNormalizer.Normalize(attrHtml).Should().Be("<div title=\"a \n\n\nb\">Hi</div>");
    }

    [Fact]
    public async Task should_render_with_custom_di_services_in_standalone_test_renderer()
    {
        await using var renderer = new HtmlTestRenderer(
            configureServices: services => services.AddScoped<IScopedGreetingService, ScopedGreetingService>(),
            configureOptions: options => options.DefaultCulture = "ar-EG"
        );

        var html = await renderer.RenderAsync<MultiParamTemplate>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(MultiParamTemplate.Name)] = "نور",
                [nameof(MultiParamTemplate.Amount)] = 42m,
            },
            AbortToken
        );

        html.Should().Contain("data-lang=\"ar-EG\"").And.Contain("ScopedPrefix:نور:");
    }

    [Fact]
    public async Task should_resolve_generic_ilogger_in_standalone_test_renderer()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<LoggerInjectTemplate>(HtmlRenderOptions.ForCulture("ar-EG"), AbortToken);

        html.Should().Contain("NullLogger`1:ar-EG");
    }

    [Fact]
    public async Task should_match_rtl_arabic_print_invoice_snapshot()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderSnapshotAsync<InvoicePrintTemplate, InvoicePrintModel>(
            new InvoicePrintModel
            {
                Title = "فاتورة ضريبية",
                InvoiceNumber = "INV-2026-0042",
                CustomerName = "أحمد محمد",
                PhoneNumber = "+20 100 123 4567",
                Lines = [new("استشارة هندسية", 1250m), new("توريد أجهزة", 3500.5m)],
            },
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            AbortToken
        );

        await Verify(html, extension: "html").UseDirectory("Snapshots");
    }

    [Fact]
    public async Task should_match_rtl_arabic_email_snapshot()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderSnapshotAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            new WelcomeEmailModel
            {
                Title = "أهلاً بك في المنصة",
                Preheader = "حسابك جاهز للتفعيل",
                RecipientName = "منى علي",
                AccountCode = "ACC-2026-99",
                Balance = 1500.25m,
                ActionUrl = "https://example.com/activate?token=abc",
                ActionText = "تفعيل الحساب",
            },
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            AbortToken
        );

        await Verify(html, extension: "html").UseDirectory("Snapshots");
    }
}
