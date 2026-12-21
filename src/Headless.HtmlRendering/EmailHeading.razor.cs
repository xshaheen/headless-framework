// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe semantic heading (<c>&lt;h1&gt;</c> through <c>&lt;h6&gt;</c>) with inline typography, RTL/LTR
/// direction, and cascaded <see cref="EmailLayoutTheme"/> colors and font stack.
/// </summary>
[PublicAPI]
public sealed partial class EmailHeading : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>Gets or sets the heading level (<c>1</c> to <c>6</c>). Defaults to <c>2</c>.</summary>
    [Parameter]
    public int Level { get; set; } = 2;

    /// <summary>Gets or sets the heading text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets optional rich heading content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets the heading text color. Defaults to the cascaded <see cref="EmailLayoutTheme.TextColor"/>.
    /// </summary>
    [Parameter]
    public string? Color { get; set; }

    /// <summary>
    /// Gets or sets the font size in pixels. When <see langword="null"/>, defaults by <see cref="Level"/>
    /// (24 px for H1, 20 px for H2, 17 px for H3, 15 px for H4, 14 px for H5, 13 px for H6).
    /// </summary>
    [Parameter]
    public int? FontSizePx { get; set; }

    /// <summary>Gets or sets the font weight (<c>100</c> to <c>900</c>). Defaults to <c>700</c>.</summary>
    [Parameter]
    public int FontWeight { get; set; } = 700;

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

    private int ResolvedLevel => HtmlRenderingGuards.ValidateHeadingLevel(Level, nameof(Level));

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private bool ResolvedIsRtl => string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase);

    private string ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedIsRtl, nameof(Align));

    private string HeadingStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var color = HtmlRenderingGuards.ValidateCssValue(Color ?? theme.TextColor, nameof(Color));
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var defaultSize = ResolvedLevel switch
            {
                1 => 24,
                2 => 20,
                3 => 17,
                4 => 15,
                5 => 14,
                _ => 13,
            };
            var fontSize = HtmlRenderingGuards.FormatPositivePx(FontSizePx ?? defaultSize, nameof(FontSizePx));
            var fontWeight = HtmlRenderingGuards
                .ValidateFontWeight(FontWeight, nameof(FontWeight))
                .ToString(CultureInfo.InvariantCulture);
            var marginTop = HtmlRenderingGuards.FormatNonNegativePx(MarginTopPx, nameof(MarginTopPx));
            var marginBottom = HtmlRenderingGuards.FormatNonNegativePx(MarginBottomPx, nameof(MarginBottomPx));

            return $"margin:{marginTop}px 0 {marginBottom}px 0;font-family:{fontFamily};color:{color};font-size:{fontSize}px;font-weight:{fontWeight};line-height:1.3;direction:{ResolvedDirection};text-align:{ResolvedAlign};";
        }
    }
}
