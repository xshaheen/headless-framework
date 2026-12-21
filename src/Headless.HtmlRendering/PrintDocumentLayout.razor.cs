// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// RTL/LTR-aware printable HTML5 layout emitting <c>@page</c> sizing, repeating table headers, page-break guards,
/// logical CSS alignment, and optional header/footer slots.
/// </summary>
[PublicAPI]
public sealed partial class PrintDocumentLayout : HtmlComponentBase
{
    /// <summary>Gets or sets the document <c>&lt;title&gt;</c> (also used by browsers as the default PDF filename).</summary>
    [Parameter]
    public string? Title { get; set; }

    /// <summary>Gets or sets the standard page size. Ignored when <see cref="CustomPageSize"/> is set.</summary>
    [Parameter]
    public PrintPageSize PageSize { get; set; } = PrintPageSize.A4;

    /// <summary>
    /// Gets or sets a raw CSS <c>@page</c> <c>size</c> value (for example <c>"80mm auto"</c> or <c>"210mm 297mm"</c>)
    /// overriding <see cref="PageSize"/> and <see cref="Orientation"/>. Pass only trusted developer-authored CSS.
    /// </summary>
    [Parameter]
    public string? CustomPageSize { get; set; }

    /// <summary>Gets or sets the page orientation. Applies to A4, Letter, and Legal page sizes.</summary>
    [Parameter]
    public PrintOrientation Orientation { get; set; } = PrintOrientation.Portrait;

    /// <summary>Gets or sets the CSS <c>@page</c> margin value. Defaults to <c>"12mm"</c>. Pass only trusted CSS values.</summary>
    [Parameter]
    public string Margin { get; set; } = "12mm";

    /// <summary>Gets or sets the CSS <c>font-family</c> stack applied to the printable document. Pass only trusted CSS values.</summary>
    [Parameter]
    public string FontFamily { get; set; } =
        "'Noto Sans Arabic', 'Segoe UI', Tahoma, Arial, system-ui, -apple-system, sans-serif";

    /// <summary>
    /// Gets or sets optional trusted developer-authored CSS appended inside an extra <c>&lt;style&gt;</c> tag.
    /// Closing <c>&lt;/style</c> sequences are rejected. Never pass untrusted user input here.
    /// </summary>
    [Parameter]
    public string? CustomCss { get; set; }

    /// <summary>Gets or sets an explicit BCP-47 language tag overriding <see cref="HtmlComponentBase.Language"/>.</summary>
    [Parameter]
    public string? Lang { get; set; }

    /// <summary>Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding <see cref="HtmlComponentBase.Direction"/>.</summary>
    [Parameter]
    public string? Dir { get; set; }

    /// <summary>Gets or sets optional extra content rendered inside <c>&lt;head&gt;</c> (for example font links).</summary>
    [Parameter]
    public RenderFragment? HeadContent { get; set; }

    /// <summary>Gets or sets the optional document header rendered inside <c>&lt;header class="print-header"&gt;</c>.</summary>
    [Parameter]
    public RenderFragment? Header { get; set; }

    /// <summary>Gets or sets the main printable body content rendered inside <c>&lt;main class="print-body"&gt;</c>.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets the optional document footer rendered inside <c>&lt;footer class="print-footer"&gt;</c>.</summary>
    [Parameter]
    public RenderFragment? Footer { get; set; }

    private string? ResolvedLang
    {
        get
        {
            var value = string.IsNullOrWhiteSpace(Lang) ? Language : Lang;

            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));

    private string ValidatedCustomCss =>
        CustomCss is null ? string.Empty : HtmlRenderingGuards.ValidateCssBlock(CustomCss, nameof(CustomCss));

    private string BaseCss
    {
        get
        {
            var pageSize = HtmlRenderingGuards.ValidateCssValue(PageSizeCss, nameof(CustomPageSize));
            var margin = HtmlRenderingGuards.ValidateCssValue(Margin, nameof(Margin));
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(FontFamily, nameof(FontFamily));

            return $$"""
                @page { size: {{pageSize}}; margin: {{margin}}; }
                *, *::before, *::after { box-sizing: border-box; }
                html, body { margin: 0; padding: 0; font-family: {{fontFamily}}; color: #111827; background-color: #ffffff; line-height: 1.5; text-align: start; -webkit-print-color-adjust: exact; print-color-adjust: exact; }
                table { width: 100%; border-collapse: collapse; }
                thead { display: table-header-group; }
                tfoot { display: table-footer-group; }
                th, td { text-align: start; }
                tr, .avoid-break { break-inside: avoid; page-break-inside: avoid; }
                .page-break { break-before: page; page-break-before: always; }
                @media print { .no-print { display: none !important; } }
                """;
        }
    }

    private string PageSizeCss
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CustomPageSize))
            {
                return CustomPageSize;
            }

            if (PageSize == PrintPageSize.Thermal80mm)
            {
                return "80mm auto";
            }

            var size = PageSize switch
            {
                PrintPageSize.Letter => "letter",
                PrintPageSize.Legal => "legal",
                _ => "A4",
            };

            var orientation = Orientation == PrintOrientation.Landscape ? "landscape" : "portrait";

            return $"{size} {orientation}";
        }
    }
}
