// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe paragraph (<c>&lt;p&gt;</c>) with inline typography, RTL/LTR direction, and cascaded
/// <see cref="EmailLayoutTheme"/> colors and font stack.
/// </summary>
[PublicAPI]
public sealed partial class EmailText : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    /// <summary>Gets or sets the paragraph text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets optional rich paragraph content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets whether to use the theme's <see cref="EmailLayoutTheme.MutedTextColor"/> when
    /// <see cref="Color"/> is not explicitly supplied.
    /// </summary>
    [Parameter]
    public bool Muted { get; set; }

    /// <summary>Gets or sets an explicit text color overriding the cascaded theme color.</summary>
    [Parameter]
    public string? Color { get; set; }

    /// <summary>Gets or sets the font size in pixels. Defaults to <c>15</c>.</summary>
    [Parameter]
    public int FontSizePx { get; set; } = 15;

    /// <summary>Gets or sets the top margin in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int MarginTopPx { get; set; }

    /// <summary>Gets or sets the bottom margin in pixels. Defaults to <c>12</c>.</summary>
    [Parameter]
    public int MarginBottomPx { get; set; } = 12;

    /// <summary>
    /// Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). Defaults to
    /// <c>"right"</c> in RTL cultures and <c>"left"</c> in LTR cultures.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding
    /// <see cref="HtmlComponentBase.Direction"/>.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));

    private bool ResolvedIsRtl => string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase);

    private string ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedIsRtl, nameof(Align));

    private string TextStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var fallbackColor = Muted ? theme.MutedTextColor : theme.TextColor;
            var color = HtmlRenderingGuards.ValidateCssValue(Color ?? fallbackColor, nameof(Color));
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var fontSize = HtmlRenderingGuards.FormatPositivePx(FontSizePx, nameof(FontSizePx));
            var marginTop = HtmlRenderingGuards.FormatNonNegativePx(MarginTopPx, nameof(MarginTopPx));
            var marginBottom = HtmlRenderingGuards.FormatNonNegativePx(MarginBottomPx, nameof(MarginBottomPx));

            return $"margin:{marginTop}px 0 {marginBottom}px 0;font-family:{fontFamily};color:{color};font-size:{fontSize}px;line-height:1.6;direction:{ResolvedDirection};text-align:{ResolvedAlign};";
        }
    }
}
