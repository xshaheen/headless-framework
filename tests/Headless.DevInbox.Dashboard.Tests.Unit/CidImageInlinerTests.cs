// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DevInbox.Dashboard.Internal;
using Headless.Emails;
using Headless.Testing.Tests;

namespace Tests;

public sealed class CidImageInlinerTests : TestBase
{
    private static readonly byte[] _Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private static readonly string _PngUri = "data:image/png;base64," + Convert.ToBase64String(_Png);

    [Fact]
    public void should_inline_a_kept_png_attachment_referenced_by_its_file_name()
    {
        var html = CidImageInliner.Inline("""<img src="cid:logo.png">""", [_Kept("logo.png", "image/png")]);

        html.Should().Be($"""<img src="{_PngUri}">""");
    }

    [Fact]
    public void should_match_the_name_before_an_at_sign_ignoring_case()
    {
        var html = CidImageInliner.Inline("<img src='cid:LOGO.png@example.com'>", [_Kept("logo.png", "image/png")]);

        html.Should().Be($"<img src='{_PngUri}'>");
    }

    [Fact]
    public void should_resolve_the_type_of_an_attachment_captured_without_one_from_its_file_name()
    {
        var png = CidImageInliner.Inline("""<img src="cid:logo.png">""", [_Kept("logo.png", contentType: null)]);
        var svg = CidImageInliner.Inline("""<img src="cid:logo.svg">""", [_Kept("logo.svg", contentType: null)]);

        png.Should().Be($"""<img src="{_PngUri}">""");
        svg.Should().Be("""<img src="cid:logo.svg">""");
    }

    [Fact]
    public void should_rewrite_a_css_url_inside_a_style_attribute()
    {
        var html = CidImageInliner.Inline(
            """<td style="background: url(cid:hero.jpg)">""",
            [_Kept("hero.jpg", "image/jpeg")]
        );

        html.Should().Be($"""<td style="background: url(data:image/jpeg;base64,{Convert.ToBase64String(_Png)})">""");
    }

    [Fact]
    public void should_leave_unmatched_omitted_and_svg_references_unchanged()
    {
        const string html = """<img src="cid:missing.png"><img src="cid:big.png"><img src="cid:icon.svg">""";
        CapturedEmailAttachment[] attachments =
        [
            new()
            {
                FileName = "big.png",
                ContentType = "image/png",
                SizeBytes = 10_000,
            },
            _Kept("icon.svg", "image/svg+xml"),
        ];

        CidImageInliner.Inline(html, attachments).Should().Be(html);
    }

    [Fact]
    public void should_return_html_without_a_cid_reference_unchanged()
    {
        const string html = "<p>Hello <img src=\"https://example.com/x.png\"></p>";

        CidImageInliner.Inline(html, [_Kept("logo.png", "image/png")]).Should().BeSameAs(html);
    }

    [Fact]
    public void should_keep_repeated_references_within_the_inline_budget()
    {
        // given: an image whose data: URI is about 100 KB, referenced far more often than the budget can hold
        var image = new byte[75_000];
        var uriLength = "data:image/png;base64,".Length + Convert.ToBase64String(image).Length;
        var fits = CidImageInliner.MaxInlineLength / uriLength;
        var html = string.Concat(Enumerable.Repeat("""<img src="cid:logo.png">""", fits + 10));
        CapturedEmailAttachment[] attachments =
        [
            new()
            {
                FileName = "logo.png",
                ContentType = "image/png",
                SizeBytes = image.Length,
                Content = image,
            },
        ];

        // when
        var inlined = CidImageInliner.Inline(html, attachments);

        // then
        _Occurrences(inlined, "data:image/png").Should().Be(fits);
        _Occurrences(inlined, "cid:logo.png").Should().Be(10);
        (inlined.Length - html.Length).Should().BeLessThanOrEqualTo(CidImageInliner.MaxInlineLength);
    }

    [Fact]
    public void should_skip_an_image_larger_than_the_budget_and_still_inline_a_later_small_one()
    {
        // given: one image whose data: URI alone is past the budget, then a small one
        var huge = new byte[CidImageInliner.MaxInlineLength];
        const string html = """<img src="cid:huge.png"><img src="cid:logo.png">""";
        CapturedEmailAttachment[] attachments =
        [
            new()
            {
                FileName = "huge.png",
                ContentType = "image/png",
                SizeBytes = huge.Length,
                Content = huge,
            },
            _Kept("logo.png", "image/png"),
        ];

        // when
        var inlined = CidImageInliner.Inline(html, attachments);

        // then
        inlined.Should().Be($"""<img src="cid:huge.png"><img src="{_PngUri}">""");
    }

    private static int _Occurrences(string text, string value)
    {
        var count = 0;

        for (
            var at = text.IndexOf(value, StringComparison.Ordinal);
            at >= 0;
            at = text.IndexOf(value, at + 1, StringComparison.Ordinal)
        )
        {
            count++;
        }

        return count;
    }

    [Fact]
    public void should_inline_a_kept_png_attachment_matched_by_explicit_content_id_even_when_file_name_differs()
    {
        var html = CidImageInliner.Inline(
            """<img src="cid:brand-logo">""",
            [_Kept("logo.png", "image/png", contentId: "brand-logo")]
        );

        html.Should().Be($"""<img src="{_PngUri}">""");
    }

    [Fact]
    public void should_match_content_id_ignoring_case_and_surrounding_angle_brackets()
    {
        var html = CidImageInliner.Inline(
            """<img src="cid:brand-logo@example.com">""",
            [_Kept("logo.png", "image/png", contentId: " <BRAND-LOGO@example.com> ")]
        );

        html.Should().Be($"""<img src="{_PngUri}">""");
    }

    [Fact]
    public void should_prefer_explicit_content_id_over_another_attachment_matching_by_file_name()
    {
        byte[] secondPng = [0x89, 0x50, 0x4E, 0x47, 9, 9, 9];
        var secondUri = "data:image/png;base64," + Convert.ToBase64String(secondPng);

        var html = CidImageInliner.Inline(
            """<img src="cid:hero.png">""",
            [
                _Kept("hero.png", "image/png"),
                new()
                {
                    FileName = "different.png",
                    ContentType = "image/png",
                    ContentId = "hero.png",
                    SizeBytes = secondPng.Length,
                    Content = secondPng,
                },
            ]
        );

        html.Should().Be($"""<img src="{secondUri}">""");
    }

    [Fact]
    public void should_not_match_an_attachment_by_file_name_when_it_carries_a_different_content_id()
    {
        const string html = """<img src="cid:logo.png">""";

        CidImageInliner.Inline(html, [_Kept("logo.png", "image/png", contentId: "brand-logo")]).Should().Be(html);
    }

    [Fact]
    public void should_leave_omitted_and_svg_attachments_with_matching_content_id_unchanged()
    {
        const string html = """<img src="cid:big"><img src="cid:vector">""";
        CapturedEmailAttachment[] attachments =
        [
            new()
            {
                FileName = "big.png",
                ContentType = "image/png",
                ContentId = "big",
                SizeBytes = 10_000,
            },
            _Kept("icon.svg", "image/svg+xml", contentId: "vector"),
        ];

        CidImageInliner.Inline(html, attachments).Should().Be(html);
    }

    [Fact]
    public void should_not_fall_through_to_filename_match_when_matching_content_id_is_omitted_or_svg()
    {
        const string html = """<img src="cid:logo.png"><img src="cid:icon.png">""";
        CapturedEmailAttachment[] attachments =
        [
            new()
            {
                FileName = "big.png",
                ContentType = "image/png",
                ContentId = "logo.png",
                SizeBytes = 10_000,
            },
            _Kept("logo.png", "image/png"),
            _Kept("vector.svg", "image/svg+xml", contentId: "icon.png"),
            _Kept("icon.png", "image/png"),
        ];

        CidImageInliner.Inline(html, attachments).Should().Be(html);
    }

    [Fact]
    public void should_decode_rfc2392_percent_escapes_and_html_entities_in_cid_references()
    {
        var html = CidImageInliner.Inline(
            """<img src="cid:logo%2Fdark@example.com"><img src="cid:brand&amp;mark">""",
            [
                _Kept("dark.png", "image/png", contentId: "logo/dark@example.com"),
                _Kept("mark.png", "image/png", contentId: "brand&mark"),
            ]
        );

        html.Should().Be($"""<img src="{_PngUri}"><img src="{_PngUri}">""");
    }

    [Theory]
    [InlineData("image/png\" data-x=\"1")]
    [InlineData("image/png) ; background: red")]
    [InlineData("image/x-untrusted")]
    public void should_refuse_malformed_or_unallowlisted_image_content_types_for_cid_inlining(string contentType)
    {
        const string html = """<img src="cid:logo"><div style="background: url(cid:logo)"></div>""";

        var result = CidImageInliner.Inline(html, [_Kept("logo.png", contentType, contentId: "logo")]);

        result.Should().Be(html);
    }

    private static CapturedEmailAttachment _Kept(string fileName, string? contentType, string? contentId = null) =>
        new()
        {
            FileName = fileName,
            ContentType = contentType,
            ContentId = contentId,
            SizeBytes = _Png.Length,
            Content = _Png,
        };
}
