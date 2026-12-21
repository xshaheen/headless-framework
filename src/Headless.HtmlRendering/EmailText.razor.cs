// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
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

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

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

    /// <summary>Gets or sets an optional font weight (<c>100</c> to <c>900</c>).</summary>
    [Parameter]
    public int? FontWeight { get; set; }

    /// <summary>Gets or sets an optional unitless line height (defaults to <c>1.6</c>).</summary>
    [Parameter]
    public double? LineHeight { get; set; }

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
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding the
    /// cascaded direction.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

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
            var lineHeight = LineHeight.HasValue
                ? HtmlRenderingGuards.ValidateLineHeight(LineHeight.Value, nameof(LineHeight))
                : "1.6";
            var marginTop = HtmlRenderingGuards.FormatNonNegativePx(MarginTopPx, nameof(MarginTopPx));
            var marginBottom = HtmlRenderingGuards.FormatNonNegativePx(MarginBottomPx, nameof(MarginBottomPx));

            var sb = new StringBuilder();
            sb.Append("margin:").Append(marginTop).Append("px 0 ").Append(marginBottom).Append("px 0;");
            sb.Append("font-family:").Append(fontFamily).Append(';');
            sb.Append("color:").Append(color).Append(';');
            sb.Append("font-size:").Append(fontSize).Append("px;");

            if (FontWeight.HasValue)
            {
                var weight = HtmlRenderingGuards.ValidateFontWeight(FontWeight.Value, nameof(FontWeight));
                sb.Append("font-weight:").Append(weight.ToString(CultureInfo.InvariantCulture)).Append(';');
            }

            sb.Append("line-height:").Append(lineHeight).Append(';');
            sb.Append("direction:").Append(ResolvedDirection).Append(';');
            sb.Append("text-align:").Append(ResolvedAlign).Append(';');

            return sb.ToString();
        }
    }
}
