// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;
using Headless.HtmlRendering.Testing;
using Headless.Testing.Tests;
using Tests.Templates;

namespace Tests;

public sealed class EmailCompatibilityValidatorTests : TestBase
{
    [Fact]
    public async Task should_pass_with_zero_errors_and_zero_warnings_for_built_in_email_document_layout()
    {
        await using var renderer = new HtmlTestRenderer();

        var html = await renderer.RenderAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            new WelcomeEmailModel
            {
                Title = "Welcome",
                Preheader = "Your account is ready",
                RecipientName = "Mona",
                AccountCode = "ACC-001",
                Balance = 100m,
                ActionUrl = "https://example.com/activate",
                ActionText = "Activate",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        var report = EmailCompatibilityValidator.AssertCompatible(html, failOnWarnings: true);

        report.IsCompatible.Should().BeTrue();
        report.HasWarnings.Should().BeFalse();
        report.HtmlByteCount.Should().BePositive();
    }

    [Fact]
    public void should_flag_gmail_102kb_clip_limit_error_and_approaching_limit_warning()
    {
        var oversized =
            $"<!DOCTYPE html><html lang=\"ar\" dir=\"rtl\"><body><p>{new string('أ', 55_000)}</p></body></html>";
        var errorReport = EmailCompatibilityValidator.Validate(oversized);

        errorReport.IsCompatible.Should().BeFalse();
        errorReport.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL001");

        var approaching =
            $"<!DOCTYPE html><html lang=\"en\" dir=\"ltr\"><body><p>{new string('a', 95_000)}</p></body></html>";
        var warnReport = EmailCompatibilityValidator.Validate(approaching);

        warnReport.IsCompatible.Should().BeTrue();
        warnReport.Warnings.Should().ContainSingle(issue => issue.Code == "EMAIL002");
    }

    [Fact]
    public void should_flag_unsupported_elements_svg_and_external_stylesheets()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <head>
                <link rel="stylesheet" href="https://example.com/mail.css" />
            </head>
            <body>
                <script>alert(1)</script>
                <iframe src="https://example.com"></iframe>
                <form action="https://example.com"></form>
                <svg width="16" height="16"><circle cx="8" cy="8" r="8" /></svg>
            </body>
            </html>
            """;

        var report = EmailCompatibilityValidator.Validate(html);

        report
            .Errors.Where(issue => string.Equals(issue.Code, "EMAIL003", StringComparison.Ordinal))
            .Should()
            .HaveCount(3);
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL004");
        report.Warnings.Should().ContainSingle(issue => issue.Code == "EMAIL014");
    }

    [Fact]
    public void should_flag_unsupported_css_and_ignore_valid_vendor_prefixes_and_comments()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <head>
                <style>
                    /* display: flex; --ignored: 1; hsl(0, 0%, 0%) */
                    body { -webkit-text-size-adjust: 100%; background-position: center; }
                    @media (max-width: 600px) {
                        .card {
                            display: flex;
                            position: sticky;
                            --brand: #2563eb;
                            color: var(--brand);
                            background-color: hsl(217, 91%, 60%);
                        }
                    }
                </style>
            </head>
            <body>
                <div style="display: grid; position: fixed; color: oklch(60% 0.15 250);">Box</div>
            </body>
            </html>
            """;

        var report = EmailCompatibilityValidator.Validate(html);

        report
            .Errors.Where(issue => string.Equals(issue.Code, "EMAIL009", StringComparison.Ordinal))
            .Should()
            .HaveCount(4);
        report
            .Errors.Where(issue => string.Equals(issue.Code, "EMAIL010", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);
        report
            .Warnings.Where(issue => string.Equals(issue.Code, "EMAIL011", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);
    }

    [Fact]
    public void should_flag_missing_alt_unsafe_urls_insecure_http_and_svg_or_data_images()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <body>
                <a href="javascript:alert(1)">Bad link</a>
                <a href="http://example.com/insecure">HTTP link</a>
                <img src="https://example.com/no-alt.png" />
                <img src="https://example.com/icon.svg" alt="Icon" />
                <img src="data:image/png;base64,AAAA" alt="Inline" />
                <img src="https://example.com/decorative.png" alt="" />
                <img src="cid:logo-1" alt="Embedded logo" />
            </body>
            </html>
            """;

        var report = EmailCompatibilityValidator.Validate(html);

        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL005");
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL007");
        report.Warnings.Should().ContainSingle(issue => issue.Code == "EMAIL006");
        report
            .Warnings.Where(issue => string.Equals(issue.Code, "EMAIL008", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);

        var allowHttpReport = EmailCompatibilityValidator.Validate(
            html,
            new EmailCompatibilityOptions { AllowHttpUrls = true }
        );
        allowHttpReport.Warnings.Should().NotContain(issue => issue.Code == "EMAIL006");
    }

    [Fact]
    public void should_warn_when_full_html_document_omits_dir_or_lang_and_respect_ignored_codes()
    {
        const string html = "<html><body><p>Hello</p></body></html>";

        var report = EmailCompatibilityValidator.Validate(html);
        report.IsCompatible.Should().BeTrue();
        report.Warnings.Should().Contain(issue => issue.Code == "EMAIL012");
        report.Warnings.Should().Contain(issue => issue.Code == "EMAIL013");

        var filtered = EmailCompatibilityValidator.Validate(
            html,
            new EmailCompatibilityOptions
            {
                IgnoredCodes = new HashSet<string>(["EMAIL012", "EMAIL013"], StringComparer.Ordinal),
            }
        );
        filtered.HasWarnings.Should().BeFalse();
    }

    [Fact]
    public void should_throw_email_compatibility_exception_with_report_details_on_assert_compatible()
    {
        const string html = "<html><body><div style=\"display:flex\">Hi</div></body></html>";

        var report = EmailCompatibilityValidator.Validate(html);
        var act = () => report.AssertCompatible();

        var exception = act.Should().Throw<EmailCompatibilityException>().Which;
        exception.Report.Should().BeSameAs(report);
        exception.Message.Should().Contain("EMAIL009").And.Contain("display: flex");

        var warningsOnly = EmailCompatibilityValidator.Validate("<html><body><p>Hello</p></body></html>");
        warningsOnly.AssertCompatible(failOnWarnings: false);

        var failOnWarningsAct = () => warningsOnly.AssertCompatible(failOnWarnings: true);
        failOnWarningsAct.Should().Throw<EmailCompatibilityException>().WithMessage("*EMAIL012*");
    }

    [Fact]
    public void should_cover_validator_off_switches_and_remaining_url_and_link_edge_cases()
    {
        const string html = """
            <html>
            <head>
                <link rel="alternate stylesheet" href="https://example.com/alt.css" />
            </head>
            <body>
                <a href="https://example.com/line&#10;break">Control href</a>
                <img src="http://example.com/photo.png" />
                <img src="https://example.com/icon.svg?v=2#top" alt="Logo" />
                <img src="data:text/html,hi" alt="Bad data" />
                <img src="ftp://example.com/file.png" alt="Unsupported scheme" />
                <img src="https://example.com/ctrl&#10;.png" alt="Control src" />
            </body>
            </html>
            """;

        var defaultReport = EmailCompatibilityValidator.Validate(html);
        defaultReport
            .Errors.Where(i => string.Equals(i.Code, "EMAIL005", StringComparison.Ordinal))
            .Should()
            .HaveCount(4);
        defaultReport.Errors.Should().ContainSingle(i => i.Code == "EMAIL007");
        defaultReport.Warnings.Should().ContainSingle(i => i.Code == "EMAIL006");
        defaultReport.Warnings.Should().ContainSingle(i => i.Code == "EMAIL008");
        defaultReport.Warnings.Should().ContainSingle(i => i.Code == "EMAIL014");

        var relaxed = EmailCompatibilityValidator.Validate(
            $"<html><body><img src=\"http://example.com/photo.png\" /><p>{new string('a', 110_000)}</p></body></html>",
            new EmailCompatibilityOptions
            {
                MaxHtmlBytes = 0,
                WarnHtmlBytes = 0,
                RequireImageAlt = false,
                RequireDocumentDirection = false,
                RequireDocumentLanguage = false,
                AllowHttpUrls = true,
            }
        );
        relaxed.IsCompatible.Should().BeTrue();
        relaxed.HasWarnings.Should().BeFalse();
    }

    [Fact]
    public void should_validate_style_content_even_when_opening_style_tag_has_trailing_slash()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <head><style/>body { display: flex; }</style></head>
            <body><p>Hello</p></body>
            </html>
            """;

        var report = EmailCompatibilityValidator.Validate(html);

        report.IsCompatible.Should().BeFalse();
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL009");
    }

    [Theory]
    [InlineData("<!--><script>alert(1)</script>")]
    [InlineData("<!---><script>alert(1)</script>")]
    [InlineData("<!-- comment --!><script>alert(1)</script>")]
    public void should_validate_elements_following_abrupt_closing_comments(string html)
    {
        var report = EmailCompatibilityValidator.Validate(html);

        report.IsCompatible.Should().BeFalse();
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL003");
    }

    [Theory]
    [InlineData("<img src=\"data:image/svg+xml,<svg onload=alert(1)>\" alt=\"x\" />")]
    [InlineData("<img src=\"data:image/svg+xml;base64,PHN2Zy8+\" alt=\"x\" />")]
    public void should_flag_data_image_svg_uris_as_email005_error(string html)
    {
        var report = EmailCompatibilityValidator.Validate(html);

        report.IsCompatible.Should().BeFalse();
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL005");
        report.Warnings.Should().NotContain(issue => issue.Code == "EMAIL008");
    }

    [Fact]
    public void should_validate_css_with_nesting_quoted_braces_or_comments_and_data_uri_semicolons()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <head>
                <style>
                    .card {
                        display: flex;
                        .inner { color: red; }
                        position: fixed;
                    }
                    .quoted {
                        content: "}";
                        display: grid;
                    }
                    .icon-\( { color: red; }
                    .a\"b { color: blue; }
                    .after-escaped {
                        /* multi-line
                           comment */
                        display: inline-flex;
                    }
                </style>
            </head>
            <body>
                <div style="content: '/*'; display: flex;">a</div>
                <div style="content: 'var(--quoted)';">ignored</div>
                <div style="background: url(data:image/png;base64,AAAA) var(--bg);">b</div>
                <div style="background: url(data:image/png;base64,AAAA) hsl(0, 0%, 0%);">c</div>
            </body>
            </html>
            """;

        var report = EmailCompatibilityValidator.Validate(html);

        report
            .Errors.Where(issue => string.Equals(issue.Code, "EMAIL009", StringComparison.Ordinal))
            .Should()
            .HaveCount(5);
        report.Errors.Should().Contain(issue => issue.Code == "EMAIL009" && issue.Line == 19);
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL010");
        report.Warnings.Should().ContainSingle(issue => issue.Code == "EMAIL011");
    }

    [Theory]
    [InlineData("<div style=\"display: block flex\">x</div>")]
    [InlineData("<div style=\"display: inline flex\">x</div>")]
    [InlineData("<div style=\"display: block grid\">x</div>")]
    [InlineData("<div style=\"display: inline grid !important\">x</div>")]
    [InlineData("<style>.box { display: block flex; }</style>")]
    public void should_flag_multi_keyword_display_flex_and_grid_values(string html)
    {
        var report = EmailCompatibilityValidator.Validate(html);

        report.IsCompatible.Should().BeFalse();
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL009");
    }

    [Theory]
    [InlineData("<a href=\"javascript&colon;alert(1)\">Click</a>")]
    [InlineData("<a href=\"java&Tab;script:alert(1)\">Click</a>")]
    [InlineData("<a href=\"java&NewLine;script:alert(1)\">Click</a>")]
    [InlineData("<a href=\"&#106avascript:alert(1)\">Click</a>")]
    [InlineData("<img src=\"javascript&colon;alert(1)\" alt=\"x\" />")]
    [InlineData("<img src=\"data&colon;image/svg+xml,<svg/>\" alt=\"x\" />")]
    public void should_flag_unsafe_url_schemes_obfuscated_with_html5_entities_or_semicolonless_refs(string html)
    {
        var report = EmailCompatibilityValidator.Validate(html);

        report.IsCompatible.Should().BeFalse();
        report.Errors.Should().ContainSingle(issue => issue.Code == "EMAIL005");
    }
}
