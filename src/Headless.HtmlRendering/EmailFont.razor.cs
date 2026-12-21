// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe <c>@font-face</c> declaration with Outlook <c>mso-font-alt</c> fallback, intended for placement inside
/// <see cref="EmailDocumentLayout.HeadContent"/>.
/// </summary>
/// <remarks>
/// Not all email clients load web fonts; <see cref="FallbackFontFamily"/> and <see cref="MsoFallbackFont"/> ensure
/// Outlook and Gmail degrade to a predictable system font instead of Times New Roman. When registering multiple
/// weights for the same font family, set <see cref="ApplyGlobally"/> to <see langword="false"/> on the additional
/// <see cref="EmailFont"/> declarations so the global <c>* { font-family: ... }</c> rule is emitted once.
/// </remarks>
[PublicAPI]
public sealed partial class EmailFont : ComponentBase
{
    /// <summary>
    /// Gets or sets the single primary font family name (for example <c>"Inter"</c> or <c>"Cairo"</c>). Put fallback
    /// fonts in <see cref="FallbackFontFamily"/>.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string FontFamily { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the CSS fallback font stack (for example <c>"Arial, Helvetica, sans-serif"</c>). Defaults to
    /// <c>"Arial, Helvetica, sans-serif"</c>.
    /// </summary>
    [Parameter]
    public string FallbackFontFamily { get; set; } = "Arial, Helvetica, sans-serif";

    /// <summary>
    /// Gets or sets the Outlook <c>mso-font-alt</c> fallback font name. When <see langword="null"/>, uses the first
    /// font in <see cref="FallbackFontFamily"/>.
    /// </summary>
    [Parameter]
    public string? MsoFallbackFont { get; set; }

    /// <summary>
    /// Gets or sets an optional <c>https://</c> or <c>http://</c> URL to the hosted web font file.
    /// </summary>
    [Parameter]
    public string? WebFontUrl { get; set; }

    /// <summary>
    /// Gets or sets the web font format passed to CSS <c>format('...')</c> (<c>"woff2"</c>, <c>"woff"</c>,
    /// <c>"truetype"</c>, <c>"opentype"</c>, <c>"embedded-opentype"</c>, or <c>"svg"</c>). Defaults to
    /// <c>"woff2"</c>.
    /// </summary>
    [Parameter]
    public string WebFontFormat { get; set; } = "woff2";

    /// <summary>Gets or sets the CSS <c>font-weight</c> descriptor. Defaults to <c>"400"</c>.</summary>
    [Parameter]
    public string FontWeight { get; set; } = "400";

    /// <summary>
    /// Gets or sets the CSS <c>font-style</c> descriptor (<c>"normal"</c>, <c>"italic"</c>, or <c>"oblique"</c>).
    /// Defaults to <c>"normal"</c>.
    /// </summary>
    [Parameter]
    public string FontStyle { get; set; } = "normal";

    /// <summary>
    /// Gets or sets whether to emit a global <c>* { font-family: ... }</c> rule alongside <c>@font-face</c>. Defaults
    /// to <see langword="true"/>.
    /// </summary>
    [Parameter]
    public bool ApplyGlobally { get; set; } = true;

    private string StyleElement
    {
        get
        {
            var fontFamily = HtmlRenderingGuards.ValidateFontFamilyName(FontFamily, nameof(FontFamily));
            var fallbackStack = HtmlRenderingGuards.ValidateCssValue(FallbackFontFamily, nameof(FallbackFontFamily));
            var msoFallback = string.IsNullOrWhiteSpace(MsoFallbackFont)
                ? HtmlRenderingGuards.ExtractFirstFontFamily(fallbackStack, nameof(FallbackFontFamily))
                : HtmlRenderingGuards.ValidateFontFamilyName(MsoFallbackFont, nameof(MsoFallbackFont));
            var fontStyle = HtmlRenderingGuards.ValidateFontStyle(FontStyle, nameof(FontStyle));
            var fontWeight = HtmlRenderingGuards.ValidateCssFontWeight(FontWeight, nameof(FontWeight));

            var sb = new StringBuilder();
            sb.AppendLine("<style>");
            sb.AppendLine("@font-face {");
            sb.Append("  font-family: '").Append(fontFamily).AppendLine("';");
            sb.Append("  font-style: ").Append(fontStyle).AppendLine(";");
            sb.Append("  font-weight: ").Append(fontWeight).AppendLine(";");
            sb.Append("  mso-font-alt: '").Append(msoFallback).AppendLine("';");

            if (!string.IsNullOrWhiteSpace(WebFontUrl))
            {
                var url = HtmlRenderingGuards.ValidateWebFontUrl(WebFontUrl, nameof(WebFontUrl));
                var format = HtmlRenderingGuards.ValidateFontFormat(WebFontFormat, nameof(WebFontFormat));
                sb.Append("  src: url(").Append(url).Append(") format('").Append(format).AppendLine("');");
            }

            sb.AppendLine("}");

            if (ApplyGlobally)
            {
                sb.Append("* { font-family: '")
                    .Append(fontFamily)
                    .Append("', ")
                    .Append(fallbackStack)
                    .AppendLine("; }");
            }

            sb.Append("</style>");
            return sb.ToString();
        }
    }
}
