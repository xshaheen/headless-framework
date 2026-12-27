// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;
using Headless.HtmlRendering.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Templates;

namespace Tests;

public sealed class HtmlPlainTextTests : TestBase
{
    [Fact]
    public void should_throw_when_html_is_null()
    {
        var act = () => HtmlPlainText.Convert(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n\t  ")]
    public void should_return_empty_string_for_empty_or_whitespace_html(string input)
    {
        HtmlPlainText.Convert(input).Should().BeEmpty();
    }

    [Fact]
    public void should_strip_head_styles_scripts_comments_mso_conditionals_and_hidden_preheaders()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en" dir="ltr">
            <head>
                <title>Ignored Title</title>
                <style>body > table { color: red; } /* <p>not content</p> */</style>
                <script>if (a < b) { alert("ignored"); }</script>
            </head>
            <body>
                <div data-skip-in-text="true">Preheader marked skip</div>
                <div style="display: none; max-height: 0;">Hidden inline preheader</div>
                <div style="mso-hide:all;">Outlook-hidden preheader</div>
                <!--[if mso]><table><tr><td>MSO wrapper only</td></tr></table><![endif]-->
                <!--[if !mso]><!--><p>Visible paragraph</p><!--<![endif]-->
                <svg><text>SVG text</text></svg>
                <noscript>Noscript fallback</noscript>
                <p>Second &amp; final &lt;paragraph&gt;</p>
            </body>
            </html>
            """;

        var plain = HtmlPlainText.Convert(html);

        plain.Should().Be("Visible paragraph\n\nSecond & final <paragraph>");
    }

    [Fact]
    public void should_format_links_as_label_with_url_and_suppress_redundant_or_fragment_hrefs()
    {
        const string html = """
            <p>Click <a href="https://example.com/activate">Activate account</a> now.</p>
            <p>Direct: <a href="https://example.com/direct">https://example.com/direct</a></p>
            <p>Email: <a href="mailto:support@example.com">Support Team</a> or <a href="mailto:help@example.com">help@example.com</a></p>
            <p>Phone: <a href="tel:+201001234567">Call us</a></p>
            <p>Jump: <a href="#details">See details</a></p>
            <p>Empty label: <a href="https://example.com/empty"></a></p>
            """;

        var plain = HtmlPlainText.Convert(html);

        plain
            .Should()
            .Be(
                """
                Click Activate account (https://example.com/activate) now.

                Direct: https://example.com/direct

                Email: Support Team (support@example.com) or help@example.com

                Phone: Call us (+201001234567)

                Jump: See details

                Empty label: https://example.com/empty
                """.Replace("\r\n", "\n", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_omit_link_urls_when_preserve_links_is_false()
    {
        const string html = """<p><a href="https://example.com/go">Continue</a></p>""";

        var plain = HtmlPlainText.Convert(html, new HtmlPlainTextOptions { PreserveLinks = false });

        plain.Should().Be("Continue");
    }

    [Fact]
    public void should_preserve_headings_lists_blockquotes_breaks_dividers_and_preformatted_blocks()
    {
        const string html = """
            <h1>Order Confirmed</h1>
            <p>Line one<br />Line two</p>
            <ul>
                <li>First item
                    <ul>
                        <li>Nested bullet</li>
                    </ul>
                </li>
                <li>Second item</li>
            </ul>
            <ol start="9">
                <li>Ninth step</li>
                <li>Tenth step</li>
            </ol>
            <blockquote>Quoted note<br>second line</blockquote>
            <hr />
            <pre>  code   line 1
              code   line 2</pre>
            """;

        var plain = HtmlPlainText.Convert(html, new HtmlPlainTextOptions { DividerText = "---" });

        plain
            .Should()
            .Be(
                """
                Order Confirmed

                Line one
                Line two

                - First item
                  - Nested bullet
                - Second item

                9.  Ninth step
                10. Tenth step

                > Quoted note
                > second line

                ---

                  code   line 1
                  code   line 2
                """.Replace("\r\n", "\n", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_skip_images_by_default_and_emit_alt_text_when_enabled()
    {
        const string html = """<p>Logo: <img src="https://example.com/logo.png" alt="Brand Logo" /> Hello</p>""";

        HtmlPlainText.Convert(html).Should().Be("Logo: Hello");
        HtmlPlainText
            .Convert(html, new HtmlPlainTextOptions { IncludeImageAltText = true })
            .Should()
            .Be("Logo: Brand Logo Hello");
    }

    [Fact]
    public void should_separate_layout_table_cells_and_collapse_empty_spacer_cells()
    {
        const string html = """
            <table>
                <tr><td>Header</td></tr>
                <tr><td>&nbsp;</td></tr>
                <tr><td>Body cell</td><td>Value cell</td></tr>
            </table>
            """;

        HtmlPlainText.Convert(html).Should().Be("Header\nBody cell\nValue cell");
    }

    [Fact]
    public void should_handle_implicitly_closed_paragraphs_and_list_items()
    {
        const string html = "<p>First<p>Second<ul><li>One<li>Two</ul>";

        HtmlPlainText.Convert(html).Should().Be("First\n\nSecond\n\n- One\n- Two");
    }

    [Fact]
    public async Task should_render_rtl_arabic_email_to_html_and_clean_plain_text_via_render_email_async()
    {
        await using var renderer = new HtmlTestRenderer();

        var email = await renderer.RenderEmailAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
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
            cancellationToken: AbortToken
        );

        email.Html.Should().Contain("lang=\"ar-EG\"").And.Contain("dir=\"rtl\"");
        email.PlainText.Should().NotContain("حسابك جاهز للتفعيل");
        email.PlainText.Should().NotContain("mso-table-lspace");
        email.PlainText.Should().Contain("أهلاً بك في المنصة");
        email.PlainText.Should().Contain("مرحباً منى علي");
        email.PlainText.Should().Contain("رقم الحساب: ACC-2026-99");
        email.PlainText.Should().Contain("الرصيد: 1,500.25");
        email.PlainText.Should().Contain("تفعيل الحساب (https://example.com/activate?token=abc)");
        email.PlainText.Should().Contain("شكراً لانضمامك.");
    }

    [Fact]
    public async Task should_support_parameterless_and_dictionary_render_email_async_overloads()
    {
        await using var renderer = new HtmlTestRenderer(configureServices: services =>
            services.AddScoped<IScopedGreetingService, ScopedGreetingService>()
        );

        var parameterless = await renderer.RenderEmailAsync<ParameterlessDocTemplate>(
            HtmlRenderOptions.ForCulture("en-US"),
            cancellationToken: AbortToken
        );
        parameterless.Html.Should().Contain("<html lang=\"en-US\" dir=\"ltr\">");
        parameterless.PlainText.Should().Be("Locale=en-US;Dir=ltr;Formatted=1,234.50");

        var withParams = await renderer.RenderEmailAsync<MultiParamTemplate>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(MultiParamTemplate.Name)] = "Nour",
                [nameof(MultiParamTemplate.Amount)] = 15m,
            },
            HtmlRenderOptions.ForCulture("en-US"),
            cancellationToken: AbortToken
        );
        withParams.PlainText.Should().Contain("Nour");

        // Verify non-default HtmlPlainTextOptions flows through RenderEmailAsync
        var noLinks = await renderer.RenderEmailAsync<WelcomeEmailTemplate, WelcomeEmailModel>(
            new WelcomeEmailModel
            {
                Title = "Welcome",
                Preheader = "Hidden",
                RecipientName = "Nour",
                AccountCode = "A1",
                Balance = 10m,
                ActionUrl = "https://example.com/go?a=1&b=2",
                ActionText = "Open",
            },
            HtmlRenderOptions.ForCulture("en-US"),
            new HtmlPlainTextOptions { PreserveLinks = false },
            AbortToken
        );
        noLinks.PlainText.Should().Contain("Open").And.NotContain("https://example.com/go");

        // Verify null dictionary check and cancellation propagation
        var nullDict = () => renderer.RenderEmailAsync<MultiParamTemplate>(parameters: null!).AsTask();
        await nullDict.Should().ThrowAsync<ArgumentNullException>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var canceled = () => renderer.RenderEmailAsync<ParameterlessDocTemplate>(cancellationToken: cts.Token).AsTask();
        await canceled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void should_decode_encoded_query_params_and_handle_nested_ol_dl_cdata_and_table_breaks()
    {
        const string html = """
            <p><a href="https://example.com/verify?a=1&amp;b=2">Verify</a></p>
            <p><a href="https://example.com/verify?a=1&amp;b=2">https://example.com/verify?a=1&amp;b=2</a></p>
            <p><a href="https://example.com/img-link"><img src="https://example.com/a.png" alt="" /></a></p>
            <ol>
                <li>Step 1
                    <ol>
                        <li>Sub 1</li>
                        <li>Sub 2</li>
                    </ol>
                </li>
            </ol>
            <dl><dt>Term</dt><dd>Definition</dd></dl>
            <table><tr><td>Line A<br />Line B</td></tr></table>
            <![CDATA[Raw & literal]]>
            """;

        var plain = HtmlPlainText.Convert(html);

        plain.Should().Contain("Verify (https://example.com/verify?a=1&b=2)");
        plain.Should().Contain("\nhttps://example.com/verify?a=1&b=2\n");
        plain.Should().Contain("\nhttps://example.com/img-link\n");
        plain.Should().Contain("1. Step 1\n   1. Sub 1\n   2. Sub 2");
        plain.Should().Contain("Term\nDefinition");
        plain.Should().Contain("Line A\nLine B");
        plain.Should().Contain("Raw & literal");
    }

    [Fact]
    public void should_ignore_self_closing_slash_on_non_void_html_elements()
    {
        const string html = """
            <style/>body { display: flex; }</style>
            <script/>alert(1)</script>
            <div style="display:none"/>Hidden preheader</div>
            <svg/><p>Visible body</p>
            """;

        HtmlPlainText.Convert(html).Should().Be("Visible body");
    }

    [Theory]
    [InlineData("<!--><p>Body</p>")]
    [InlineData("<!---><p>Body</p>")]
    [InlineData("<!----><p>Body</p>")]
    [InlineData("<!-- comment --!><p>Body</p>")]
    public void should_close_abrupt_empty_html_comments_without_swallowing_following_content(string html)
    {
        HtmlPlainText.Convert(html).Should().Be("Body");
    }

    [Fact]
    public void should_auto_close_implicit_parents_across_nested_inline_and_paragraph_tags()
    {
        HtmlPlainText
            .Convert("<ol><li><p>First<li><p>Second</ol>")
            .Should()
            .Be("1. First\n\n2. Second")
            .And.Be(HtmlPlainText.Convert("<ol><li><p>First</p></li><li><p>Second</p></li></ol>"));
        HtmlPlainText.Convert("<ol><li><b>First<li>Second</ol>").Should().Be("1. First\n2. Second");
        HtmlPlainText.Convert("<table><tr><td><b>A<td>B<tr><td>C</table>").Should().Be("A\nB\nC");
        HtmlPlainText
            .Convert("<table><tr><td><p>A<td>B<tr><td>C</table>")
            .Should()
            .Be("A\n\nB\nC")
            .And.Be(HtmlPlainText.Convert("<table><tr><td><p>A</p></td><td>B</td></tr><tr><td>C</td></tr></table>"));
        HtmlPlainText
            .Convert("<ul><li>Outer<ul><li>Inner1<li>Inner2</ul></li></ul>")
            .Should()
            .Be("- Outer\n  - Inner1\n  - Inner2");
    }

    [Fact]
    public void should_not_close_enclosing_lists_or_tables_on_stray_inline_end_tags()
    {
        HtmlPlainText
            .Convert("<b><ol><li>First</b> item</li><li>Second</li></ol>")
            .Should()
            .Be("1. First item\n2. Second");
        HtmlPlainText.Convert("<b><table><tr><td>Cell 1</b>Cell 2</td></tr></table>").Should().Be("Cell 1Cell 2");
        HtmlPlainText
            .Convert("<div style=\"display:none\"><ul><li>Hidden</div><p>Visible body</p>")
            .Should()
            .Be("Visible body");
    }

    [Fact]
    public void should_preserve_content_outside_body_and_handle_empty_body_consistently()
    {
        HtmlPlainText
            .Convert("<html><body><p>Main</p></body><p>Unsubscribe footer</p></html>")
            .Should()
            .Be("Main\n\nUnsubscribe footer");
        HtmlPlainText.Convert("<div>Banner</div><body><p>Main</p></body>").Should().Be("Banner\n\nMain");
        HtmlPlainText.Convert("<html><p>Outside</p><body></body></html>").Should().Be("Outside");
        HtmlPlainText.Convert("<html><p>Outside</p><body> </body></html>").Should().Be("Outside");
    }

    [Fact]
    public void should_convert_deeply_nested_blocks_with_linear_allocations()
    {
        const int depth = 3_000;
        var html =
            string.Concat(Enumerable.Repeat("<div>x", depth)) + string.Concat(Enumerable.Repeat("</div>", depth));
        var expected = string.Join("\n\n", Enumerable.Repeat("x", depth));

        // Warm up static tables and JIT before measuring thread allocations.
        _ = HtmlPlainText.Convert("<div>x</div>");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = HtmlPlainText.Convert(html);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        actual.Should().Be(expected);
        allocated.Should().BeLessThan(5_000_000);
    }

    [Fact]
    public void should_strip_zero_width_space_without_inserting_visible_spaces()
    {
        HtmlPlainText.Convert("<p>Code: ORD-2026-&#8203;0001</p>").Should().Be("Code: ORD-2026-0001");
        HtmlPlainText.Convert("<p>https://example.com/&#8203;activate</p>").Should().Be("https://example.com/activate");
        HtmlPlainText.Convert("<p>user&#8203;@example.com</p>").Should().Be("user@example.com");
        HtmlPlainText
            .Convert("<table><tr><td>A</td></tr><tr><td>&#8203;</td></tr><tr><td>B</td></tr></table>")
            .Should()
            .Be("A\nB");
    }

    [Fact]
    public void should_handle_large_ordered_list_starts_reversed_and_li_value_attributes()
    {
        HtmlPlainText
            .Convert("<ol start=\"2147483647\"><li>First<br>cont</li><li>Second</li></ol>")
            .Should()
            .Be("2147483647. First\n            cont\n2147483648. Second");
        HtmlPlainText.Convert("<ol reversed><li>A</li><li>B</li><li>C</li></ol>").Should().Be("3. A\n2. B\n1. C");
        HtmlPlainText
            .Convert("<ol><li>A</li><li value=\"10\">B</li><li>C</li></ol>")
            .Should()
            .Be("1.  A\n10. B\n11. C");
        HtmlPlainText
            .Convert("<ol reversed><li>A</li><li value=\"10\">B</li><li>C</li></ol>")
            .Should()
            .Be("3.  A\n10. B\n9.  C");
        HtmlPlainText.Convert("<ol reversed><li>A</li><li hidden>B</li><li>C</li></ol>").Should().Be("2. A\n1. C");
        HtmlPlainText
            .Convert("<ol><li>A</li><li hidden value=\"10000\">B</li><li>C</li></ol>")
            .Should()
            .Be("1. A\n2. C");
    }

    [Fact]
    public void should_preserve_trailing_whitespace_inside_anchors_before_following_text()
    {
        HtmlPlainText
            .Convert("<p>Click <a href=\"https://example.com\">Open </a>now.</p>")
            .Should()
            .Be("Click Open (https://example.com) now.");
        HtmlPlainText
            .Convert("<p><a href=\"https://example.com\">\n Open\n</a>now.</p>")
            .Should()
            .Be("Open (https://example.com) now.");
        HtmlPlainText
            .Convert("<p><a href=\"https://example.com\"> </a>after</p>")
            .Should()
            .Be("https://example.com after");
        HtmlPlainText
            .Convert("<p>Click <a href=\"https://example.com\"></a>.</p>")
            .Should()
            .Be("Click https://example.com.");
        HtmlPlainText
            .Convert("<p>Click <a href=\"https://example.com\">Open<br></a>now.</p>")
            .Should()
            .Be("Click Open (https://example.com)\nnow.");
        HtmlPlainText
            .Convert("<a href=\"https://example.com\"><p>Open</p></a><p>Next</p>")
            .Should()
            .Be("Open (https://example.com)\n\nNext");
    }

    [Fact]
    public void should_skip_elements_with_css_comments_in_hidden_styles_or_hidden_attribute()
    {
        HtmlPlainText
            .Convert("<div style=\"/* preheader */ display: none\">Secret preheader</div><p>Body</p>")
            .Should()
            .Be("Body");
        HtmlPlainText.Convert("<div style=\"display: /* hide */ none\">Secret</div><p>Body</p>").Should().Be("Body");
        HtmlPlainText
            .Convert("<div style=\"content: '/*'; display: none\">Secret</div><p>Body</p>")
            .Should()
            .Be("Body");
        HtmlPlainText.Convert("<div hidden>Hidden note</div><p>Body</p>").Should().Be("Body");
        HtmlPlainText
            .Convert("<div hidden=\"until-found\">Searchable</div><p>Body</p>")
            .Should()
            .Be("Searchable\n\nBody");
    }
}
