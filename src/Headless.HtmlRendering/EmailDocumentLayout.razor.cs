// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-client-compatible, RTL/LTR-aware table-based HTML layout with inline styles, Outlook MSO fixed-width
/// wrappers, hidden preheader text, cascaded <see cref="EmailLayoutTheme"/> tokens, and physical
/// <c>align</c>/<c>text-align</c> attributes.
/// </summary>
[PublicAPI]
public sealed partial class EmailDocumentLayout : HtmlComponentBase
{
    /// <summary>Gets or sets the HTML <c>&lt;title&gt;</c> element text.</summary>
    [Parameter]
    public string? Title { get; set; }

    /// <summary>Gets or sets optional hidden preview text displayed beside the subject line in email clients.</summary>
    [Parameter]
    public string? Preheader { get; set; }

    /// <summary>Gets or sets visual theme tokens. Defaults to <see cref="EmailLayoutTheme.Default"/>.</summary>
    [Parameter]
    public EmailLayoutTheme? Theme { get; set; }

    /// <summary>Gets or sets an explicit BCP-47 language tag overriding <see cref="HtmlComponentBase.Language"/>.</summary>
    [Parameter]
    public string? Lang { get; set; }

    /// <summary>Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding <see cref="HtmlComponentBase.Direction"/>.</summary>
    [Parameter]
    public string? Dir { get; set; }

    /// <summary>Gets or sets optional extra content rendered inside <c>&lt;head&gt;</c>.</summary>
    [Parameter]
    public RenderFragment? HeadContent { get; set; }

    /// <summary>Gets or sets the optional email header cell (for example brand logo or heading).</summary>
    [Parameter]
    public RenderFragment? Header { get; set; }

    /// <summary>Gets or sets the main email body content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets the optional email footer cell (for example legal notice or support links).</summary>
    [Parameter]
    public RenderFragment? Footer { get; set; }

    private EmailLayoutTheme ActiveTheme => Theme ?? EmailLayoutTheme.Default;

    private string BgColor =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.BackgroundColor, nameof(EmailLayoutTheme.BackgroundColor));

    private string SurfaceColor =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.SurfaceColor, nameof(EmailLayoutTheme.SurfaceColor));

    private string TextColor =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.TextColor, nameof(EmailLayoutTheme.TextColor));

    private string MutedTextColor =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.MutedTextColor, nameof(EmailLayoutTheme.MutedTextColor));

    private string BorderColor =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.BorderColor, nameof(EmailLayoutTheme.BorderColor));

    private string FontFamily =>
        HtmlRenderingGuards.ValidateCssValue(ActiveTheme.FontFamily, nameof(EmailLayoutTheme.FontFamily));

    private string MaxWidthPx =>
        HtmlRenderingGuards.FormatPositivePx(ActiveTheme.MaxWidthPx, nameof(EmailLayoutTheme.MaxWidthPx));

    private string BorderRadiusPx =>
        HtmlRenderingGuards.FormatNonNegativePx(ActiveTheme.BorderRadiusPx, nameof(EmailLayoutTheme.BorderRadiusPx));

    private string ContentPaddingPx =>
        HtmlRenderingGuards.FormatNonNegativePx(
            ActiveTheme.ContentPaddingPx,
            nameof(EmailLayoutTheme.ContentPaddingPx)
        );

    private string? ResolvedLang
    {
        get
        {
            var value = string.IsNullOrWhiteSpace(Lang) ? Language : Lang;

            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));

    private EmailDirectionScope ActiveDirectionScope => new(ResolvedDirection);

    private string? TextAlign =>
        string.Equals(ResolvedDirection, "auto", StringComparison.OrdinalIgnoreCase) ? null
        : string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase) ? "right"
        : "left";

    private string BodyDirectionCss =>
        string.Equals(ResolvedDirection, "auto", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"direction:{ResolvedDirection};";

    private string CellDirectionAndAlignCss =>
        HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, TextAlign);

    // Pads short preheaders with non-breaking space + ZWNJ pairs (omitting U+200E/U+200F, which spam filters flag
    // as hidden text) so inbox clients do not pull body text onto the preview line.
    private string PreheaderPadding
    {
        get
        {
            var preheaderLength = Preheader?.Length ?? 0;
            var pairs = Math.Clamp((90 - preheaderLength + 1) / 2, 6, 45);
            return string.Concat(Enumerable.Repeat("&nbsp;&zwnj;", pairs));
        }
    }
}
