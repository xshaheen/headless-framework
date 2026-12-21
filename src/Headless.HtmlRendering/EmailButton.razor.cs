// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe inline-styled call-to-action link button wrapped in a presentation table cell. Inherits its default
/// background color from the enclosing <see cref="EmailDocumentLayout"/> <see cref="EmailLayoutTheme.AccentColor"/>.
/// </summary>
[PublicAPI]
public sealed partial class EmailButton : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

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

    /// <summary>Gets or sets the button text color. Defaults to <c>"#ffffff"</c>.</summary>
    [Parameter]
    public string TextColor { get; set; } = "#ffffff";

    /// <summary>Gets or sets the button border radius in pixels. Defaults to <c>6</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; } = 6;

    /// <summary>Gets or sets the button font size in pixels. Defaults to <c>15</c>.</summary>
    [Parameter]
    public int FontSizePx { get; set; } = 15;

    /// <summary>Gets or sets the vertical margin above and below the button in pixels. Defaults to <c>16</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; } = 16;

    /// <summary>
    /// Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). When
    /// <see langword="null"/>, aligns to <c>"right"</c> for RTL cultures and <c>"left"</c> for LTR cultures.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    private string ResolvedHref => HtmlRenderingGuards.ValidateHref(Href, nameof(Href));

    private string ResolvedBackgroundColor =>
        HtmlRenderingGuards.ValidateCssValue(
            BackgroundColor ?? Theme?.AccentColor ?? EmailLayoutTheme.Default.AccentColor,
            nameof(BackgroundColor)
        );

    private string ResolvedTextColor => HtmlRenderingGuards.ValidateCssValue(TextColor, nameof(TextColor));

    private string ResolvedBorderRadiusPx =>
        HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));

    private string ResolvedFontSizePx => HtmlRenderingGuards.FormatPositivePx(FontSizePx, nameof(FontSizePx));

    private string ResolvedVerticalMarginPx =>
        HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));

    private string ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, IsRightToLeft, nameof(Align));
}
