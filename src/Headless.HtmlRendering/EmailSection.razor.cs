// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe presentation table section that groups content blocks with optional background color, border, rounded
/// corners, and padding split onto the inner cell for Outlook compatibility.
/// </summary>
[PublicAPI]
public sealed partial class EmailSection : HtmlComponentBase
{
    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>Gets or sets the section body content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets an optional background color for the section.</summary>
    [Parameter]
    public string? BackgroundColor { get; set; }

    /// <summary>Gets or sets an optional 1 px solid border color for the section.</summary>
    [Parameter]
    public string? BorderColor { get; set; }

    /// <summary>Gets or sets the corner radius in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; }

    /// <summary>Gets or sets the uniform inner cell padding in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int PaddingPx { get; set; }

    /// <summary>Gets or sets an optional vertical inner cell padding in pixels overriding <see cref="PaddingPx"/>.</summary>
    [Parameter]
    public int? PaddingVerticalPx { get; set; }

    /// <summary>Gets or sets an optional horizontal inner cell padding in pixels overriding <see cref="PaddingPx"/>.</summary>
    [Parameter]
    public int? PaddingHorizontalPx { get; set; }

    /// <summary>Gets or sets the outer vertical margin above and below the section in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; }

    /// <summary>Gets or sets an optional top margin in pixels overriding <see cref="VerticalMarginPx"/>.</summary>
    [Parameter]
    public int? MarginTopPx { get; set; }

    /// <summary>Gets or sets an optional bottom margin in pixels overriding <see cref="VerticalMarginPx"/>.</summary>
    [Parameter]
    public int? MarginBottomPx { get; set; }

    /// <summary>
    /// Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). Defaults to
    /// <c>"right"</c> in RTL cultures and <c>"left"</c> in LTR cultures.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding and
    /// cascading to nested email primitives.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private EmailDirectionScope? ChildDirectionScope =>
        string.IsNullOrWhiteSpace(Dir) ? null : new EmailDirectionScope(ResolvedDirection);

    private bool ResolvedIsRtl => string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase);

    private string ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedIsRtl, nameof(Align));

    private string TableStyle
    {
        get
        {
            var margin = HtmlRenderingGuards.FormatVerticalMarginCss(
                VerticalMarginPx,
                MarginTopPx,
                MarginBottomPx,
                nameof(VerticalMarginPx),
                nameof(MarginTopPx),
                nameof(MarginBottomPx)
            );
            var sb = new StringBuilder();
            sb.Append("margin:").Append(margin).Append(";width:100%;");

            if (!string.IsNullOrWhiteSpace(BackgroundColor))
            {
                var bg = HtmlRenderingGuards.ValidateCssValue(BackgroundColor, nameof(BackgroundColor));
                sb.Append("background-color:").Append(bg).Append(';');
            }

            if (!string.IsNullOrWhiteSpace(BorderColor))
            {
                var border = HtmlRenderingGuards.ValidateCssValue(BorderColor, nameof(BorderColor));
                sb.Append("border:1px solid ").Append(border).Append(';');
            }

            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));
            if (BorderRadiusPx > 0)
            {
                sb.Append("border-radius:").Append(radius).Append("px;border-collapse:separate;");
            }

            return sb.ToString();
        }
    }

    private string CellStyle
    {
        get
        {
            var padding = HtmlRenderingGuards.FormatPaddingCss(
                PaddingPx,
                PaddingVerticalPx,
                PaddingHorizontalPx,
                nameof(PaddingPx),
                nameof(PaddingVerticalPx),
                nameof(PaddingHorizontalPx)
            );
            return $"padding:{padding};direction:{ResolvedDirection};text-align:{ResolvedAlign};";
        }
    }
}
