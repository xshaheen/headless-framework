// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe image with Outlook-compatible inline resets, validated <see cref="Src"/> URI, optional clickable
/// <see cref="Href"/>, and required <see cref="Alt"/> attribute (pass <see cref="string.Empty"/> for purely
/// decorative images).
/// </summary>
public sealed partial class EmailImage : ComponentBase
{
    /// <summary>
    /// Gets or sets the image URL. Must be a valid <c>https</c>, <c>http</c>, or <c>cid</c> URI, or a non-SVG
    /// <c>data:image/</c> URI.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string Src { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the alternative text for accessibility and image-blocked email clients. Pass
    /// <see cref="string.Empty"/> for decorative images; <see langword="null"/> is rejected.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string Alt { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional link URL wrapping the image (for example a brand logo or banner CTA). Must be a valid
    /// <c>http</c>, <c>https</c>, <c>mailto</c>, or <c>tel</c> URI, or a <c>#</c> fragment.
    /// </summary>
    [Parameter]
    public string? Href { get; set; }

    /// <summary>Gets or sets an optional positive image width in pixels.</summary>
    [Parameter]
    public int? WidthPx { get; set; }

    /// <summary>Gets or sets an optional positive image height in pixels.</summary>
    [Parameter]
    public int? HeightPx { get; set; }

    /// <summary>Gets or sets the corner radius in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; }

    /// <summary>Gets or sets the vertical margin above and below the image in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; }

    /// <summary>
    /// Gets or sets an optional horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). When set,
    /// wraps the image in a presentation table cell so Outlook honors the alignment.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    private string ResolvedSrc => HtmlRenderingGuards.ValidateImageSrc(Src, nameof(Src));

    private string? ResolvedHref =>
        string.IsNullOrWhiteSpace(Href) ? null : HtmlRenderingGuards.ValidateHref(Href, nameof(Href));

    private string ResolvedAlt
    {
        get
        {
            Argument.IsNotNull(Alt, nameof(Alt));
            return Alt;
        }
    }

    private string? ResolvedWidthPx =>
        WidthPx.HasValue ? HtmlRenderingGuards.FormatPositivePx(WidthPx.Value, nameof(WidthPx)) : null;

    private string? ResolvedHeightPx =>
        HeightPx.HasValue ? HtmlRenderingGuards.FormatPositivePx(HeightPx.Value, nameof(HeightPx)) : null;

    private string ResolvedVerticalMarginPx =>
        HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));

    private string? ResolvedAlign =>
        string.IsNullOrWhiteSpace(Align) ? null : HtmlRenderingGuards.ValidateEmailAlign(Align, "ltr", nameof(Align));

    private bool RequiresTableWrapper
    {
        get
        {
            _ = ResolvedVerticalMarginPx;
            return ResolvedAlign is not null || VerticalMarginPx > 0;
        }
    }

    private string CellStyle => ResolvedAlign is not null ? $"padding:0;text-align:{ResolvedAlign};" : "padding:0;";

    private string ImageStyle
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append("display:block;border:0;outline:none;text-decoration:none;max-width:100%;height:auto;");

            if (ResolvedHref is null && ResolvedAlign is not null)
            {
                // Block-level <img> ignores td text-align in CSS-driven clients (especially inside RTL layouts).
                sb.Append(
                    ResolvedAlign switch
                    {
                        "center" => "margin:0 auto;",
                        "left" => "margin:0 auto 0 0;",
                        "right" => "margin:0 0 0 auto;",
                        _ => string.Empty,
                    }
                );
            }

            if (ResolvedWidthPx is not null)
            {
                sb.Append("width:").Append(ResolvedWidthPx).Append("px;");
            }

            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));
            if (BorderRadiusPx > 0)
            {
                sb.Append("border-radius:").Append(radius).Append("px;");
            }

            return sb.ToString();
        }
    }
}
