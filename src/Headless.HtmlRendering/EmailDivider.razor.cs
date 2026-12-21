// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe horizontal divider line rendered as a styled presentation table row. Inherits its default color from
/// the enclosing <see cref="EmailDocumentLayout"/> <see cref="EmailLayoutTheme.BorderColor"/>.
/// </summary>
[PublicAPI]
public sealed partial class EmailDivider : ComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    /// <summary>
    /// Gets or sets the border color of the divider. Defaults to the cascaded <see cref="EmailLayoutTheme.BorderColor"/>
    /// (or <c>"#e5e7eb"</c> outside an <see cref="EmailDocumentLayout"/>).
    /// </summary>
    [Parameter]
    public string? Color { get; set; }

    /// <summary>Gets or sets the divider line thickness in pixels. Defaults to <c>1</c>.</summary>
    [Parameter]
    public int ThicknessPx { get; set; } = 1;

    /// <summary>
    /// Gets or sets the CSS border style (<c>"solid"</c>, <c>"dashed"</c>, or <c>"dotted"</c>). Defaults to
    /// <c>"solid"</c>.
    /// </summary>
    [Parameter]
    public string Style { get; set; } = "solid";

    /// <summary>Gets or sets the vertical margin above and below the divider in pixels. Defaults to <c>16</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; } = 16;

    private string ResolvedColor =>
        HtmlRenderingGuards.ValidateCssValue(
            Color ?? Theme?.BorderColor ?? EmailLayoutTheme.Default.BorderColor,
            nameof(Color)
        );

    private string ResolvedThicknessPx => HtmlRenderingGuards.FormatPositivePx(ThicknessPx, nameof(ThicknessPx));

    private string ResolvedStyle => HtmlRenderingGuards.ValidateDividerStyle(Style, nameof(Style));

    private string ResolvedVerticalMarginPx =>
        HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));
}
