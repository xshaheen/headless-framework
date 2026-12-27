// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe inline-styled call-to-action link button wrapped in a presentation table cell with Outlook MSO
/// padding guards (<c>mso-font-width</c> / <c>mso-text-raise</c>) so button padding renders faithfully in desktop
/// Outlook. Inherits defaults from the enclosing <see cref="EmailDocumentLayout"/> <see cref="EmailLayoutTheme"/>.
/// </summary>
public sealed partial class EmailButton : HtmlComponentBase
{
    private const int _MaxButtonPaddingPx = 200;
    private const int _MaxPxPerMsoHairSpace = 10;

    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>
    /// Gets or sets the destination URL of the button link. Must be a valid <c>http</c>, <c>https</c>, <c>mailto</c>,
    /// or <c>tel</c> URI, or a <c>#</c> fragment.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string Href { get; set; } = string.Empty;

    /// <summary>Gets or sets the button label text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets optional rich button label content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets the button background color. Defaults to the cascaded <see cref="EmailLayoutTheme.AccentColor"/>
    /// (or <c>"#2563eb"</c> outside an <see cref="EmailDocumentLayout"/>).
    /// </summary>
    [Parameter]
    public string? BackgroundColor { get; set; }

    /// <summary>
    /// Gets or sets the button text color. Defaults to the cascaded <see cref="EmailLayoutTheme.AccentTextColor"/>
    /// (or <c>"#ffffff"</c> outside an <see cref="EmailDocumentLayout"/>).
    /// </summary>
    [Parameter]
    public string? TextColor { get; set; }

    /// <summary>
    /// Gets or sets an optional 1 px solid border color (useful for secondary or outline buttons).
    /// </summary>
    [Parameter]
    public string? BorderColor { get; set; }

    /// <summary>Gets or sets the vertical button padding in pixels. Defaults to <c>12</c>.</summary>
    [Parameter]
    public int PaddingVerticalPx { get; set; } = 12;

    /// <summary>Gets or sets the horizontal button padding in pixels. Defaults to <c>24</c>.</summary>
    [Parameter]
    public int PaddingHorizontalPx { get; set; } = 24;

    /// <summary>Gets or sets whether the button expands to fill 100% of its container width.</summary>
    [Parameter]
    public bool FullWidth { get; set; }

    /// <summary>Gets or sets the button border radius in pixels. Defaults to <c>6</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; } = 6;

    /// <summary>Gets or sets the button font size in pixels. Defaults to <c>15</c>.</summary>
    [Parameter]
    public int FontSizePx { get; set; } = 15;

    /// <summary>Gets or sets the vertical margin above and below the button in pixels. Defaults to <c>16</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; } = 16;

    /// <summary>Gets or sets an optional top margin in pixels overriding <see cref="VerticalMarginPx"/>.</summary>
    [Parameter]
    public int? MarginTopPx { get; set; }

    /// <summary>Gets or sets an optional bottom margin in pixels overriding <see cref="VerticalMarginPx"/>.</summary>
    [Parameter]
    public int? MarginBottomPx { get; set; }

    /// <summary>
    /// Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). When
    /// <see langword="null"/>, aligns to <c>"right"</c> for RTL cultures and <c>"left"</c> for LTR cultures.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding the
    /// cascaded direction.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private string ResolvedHref => HtmlRenderingGuards.ValidateHref(Href, nameof(Href));

    private string? ResolvedAlign
    {
        get
        {
            var validated = HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedDirection, nameof(Align));
            return FullWidth ? "center" : validated;
        }
    }

    private string CellStyle =>
        "padding:0;" + HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, ResolvedAlign);

    private int ResolvedPaddingVerticalPx => Argument.IsInclusiveBetween(PaddingVerticalPx, 0, _MaxButtonPaddingPx);

    private int ResolvedPaddingHorizontalPx => Argument.IsInclusiveBetween(PaddingHorizontalPx, 0, _MaxButtonPaddingPx);

    private string ResolvedMargin =>
        HtmlRenderingGuards.FormatVerticalMarginCss(
            VerticalMarginPx,
            MarginTopPx,
            MarginBottomPx,
            nameof(VerticalMarginPx),
            nameof(MarginTopPx),
            nameof(MarginBottomPx)
        );

    private string LinkStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var bg = HtmlRenderingGuards.ValidateCssValue(
                BackgroundColor ?? theme.AccentColor,
                nameof(BackgroundColor)
            );
            var text = HtmlRenderingGuards.ValidateCssValue(TextColor ?? theme.AccentTextColor, nameof(TextColor));
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var py = ResolvedPaddingVerticalPx.ToString(CultureInfo.InvariantCulture);
            var px = ResolvedPaddingHorizontalPx.ToString(CultureInfo.InvariantCulture);
            var fontSize = HtmlRenderingGuards.FormatPositivePx(FontSizePx, nameof(FontSizePx));
            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));

            var sb = new StringBuilder();
            sb.Append("display:inline-block;max-width:100%;mso-padding-alt:0px;");
            if (FullWidth)
            {
                sb.Append("width:100%;box-sizing:border-box;text-align:center;");
            }

            sb.Append("padding:").Append(py).Append("px ").Append(px).Append("px;");
            sb.Append("background-color:").Append(bg).Append(';');
            if (!string.IsNullOrWhiteSpace(BorderColor))
            {
                var border = HtmlRenderingGuards.ValidateCssValue(BorderColor, nameof(BorderColor));
                sb.Append("border:1px solid ").Append(border).Append(';');
            }

            sb.Append("color:").Append(text).Append(';');
            sb.Append("font-family:").Append(fontFamily).Append(';');
            sb.Append("font-size:").Append(fontSize).Append("px;");
            sb.Append("font-weight:600;line-height:100%;text-decoration:none;");
            sb.Append("border-radius:").Append(radius).Append("px;");

            return sb.ToString();
        }
    }

    private string InnerSpanStyle
    {
        get
        {
            var bottomPt = _PxToPt(ResolvedPaddingVerticalPx);
            return $"max-width:100%;display:inline-block;line-height:120%;mso-padding-alt:0px;mso-text-raise:{bottomPt};";
        }
    }

    private string LeadingMsoSpacer
    {
        get
        {
            var (fontWidthPercent, spaces) = _ComputeMsoFontWidthAndSpaces(ResolvedPaddingHorizontalPx);
            var totalRaisePt = _PxToPt(ResolvedPaddingVerticalPx * 2);
            var hairSpaces = spaces > 0 ? string.Concat(Enumerable.Repeat("&#8202;", spaces)) : string.Empty;

            return $"<!--[if mso]><i style=\"mso-font-width:{fontWidthPercent}%;mso-text-raise:{totalRaisePt}\" hidden>{hairSpaces}</i><![endif]-->";
        }
    }

    private string TrailingMsoSpacer
    {
        get
        {
            var (fontWidthPercent, spaces) = _ComputeMsoFontWidthAndSpaces(ResolvedPaddingHorizontalPx);
            var hairSpaces = spaces > 0 ? string.Concat(Enumerable.Repeat("&#8202;", spaces)) : string.Empty;

            return $"<!--[if mso]><i style=\"mso-font-width:{fontWidthPercent}%\" hidden>{hairSpaces}&#8203;</i><![endif]-->";
        }
    }

    // Outlook rejects mso-font-width values >= 500% (10 px per hair space), so horizontal padding is split across
    // floor(paddingPx / 10) + 1 &#8202; hair spaces in O(1) to keep the percentage strictly below 500%.
    private static (string FontWidthPercent, int SpaceCount) _ComputeMsoFontWidthAndSpaces(int paddingPx)
    {
        if (paddingPx <= 0)
        {
            return ("0", 0);
        }

        var spaceCount = (paddingPx / _MaxPxPerMsoHairSpace) + 1;
        var percent = Math.Round((double)paddingPx / spaceCount / 2.0 * 100.0, 2, MidpointRounding.AwayFromZero);
        return (percent.ToString("0.##", CultureInfo.InvariantCulture), spaceCount);
    }

    private static string _PxToPt(int px)
    {
        var pt = Math.Round(px * 0.75, 2, MidpointRounding.AwayFromZero);
        return pt.ToString("0.##", CultureInfo.InvariantCulture) + "pt";
    }
}
