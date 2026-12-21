// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe inline <c>&lt;code&gt;</c> pill for short identifiers, commands, invoice numbers, or tokens inside
/// paragraph or heading prose. Isolates content left-to-right by default so punctuation stays intact inside RTL text.
/// </summary>
[PublicAPI]
public sealed partial class EmailCodeInline : ComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    /// <summary>Gets or sets the code text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets optional rich inline code content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets the pill background color. Defaults to the cascaded <see cref="EmailLayoutTheme.BackgroundColor"/>.
    /// </summary>
    [Parameter]
    public string? BackgroundColor { get; set; }

    /// <summary>
    /// Gets or sets the code text color. Defaults to the cascaded <see cref="EmailLayoutTheme.TextColor"/>.
    /// </summary>
    [Parameter]
    public string? TextColor { get; set; }

    /// <summary>
    /// Gets or sets the pill border color. Defaults to the cascaded <see cref="EmailLayoutTheme.BorderColor"/>.
    /// </summary>
    [Parameter]
    public string? BorderColor { get; set; }

    /// <summary>
    /// Gets or sets an optional explicit font size in pixels. When <see langword="null"/>, scales relative to the
    /// surrounding text (<c>0.9em</c>).
    /// </summary>
    [Parameter]
    public int? FontSizePx { get; set; }

    /// <summary>Gets or sets the corner radius in pixels. Defaults to <c>4</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; } = 4;

    /// <summary>
    /// Gets or sets whether to isolate the inline code left-to-right (<c>dir="ltr"</c>). Defaults to
    /// <see langword="true"/> so tokens do not scramble inside RTL prose.
    /// </summary>
    [Parameter]
    public bool IsolateLtr { get; set; } = true;

    private string? ResolvedDir => IsolateLtr ? "ltr" : null;

    private string CodeStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var bg = HtmlRenderingGuards.ValidateCssValue(
                BackgroundColor ?? theme.BackgroundColor,
                nameof(BackgroundColor)
            );
            var color = HtmlRenderingGuards.ValidateCssValue(TextColor ?? theme.TextColor, nameof(TextColor));
            var border = HtmlRenderingGuards.ValidateCssValue(BorderColor ?? theme.BorderColor, nameof(BorderColor));
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.MonospaceFontFamily,
                nameof(EmailLayoutTheme.MonospaceFontFamily)
            );
            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));

            var sb = new StringBuilder();
            if (IsolateLtr)
            {
                sb.Append("direction:ltr;unicode-bidi:isolate;");
            }

            sb.Append("font-family:").Append(fontFamily).Append(';');
            if (FontSizePx.HasValue)
            {
                var fontSize = HtmlRenderingGuards.FormatPositivePx(FontSizePx.Value, nameof(FontSizePx));
                sb.Append("font-size:").Append(fontSize).Append("px;");
            }
            else
            {
                sb.Append("font-size:0.9em;");
            }

            sb.Append("padding:1px 5px;");
            sb.Append("background-color:").Append(bg).Append(';');
            sb.Append("border:1px solid ").Append(border).Append(';');
            sb.Append("border-radius:").Append(radius).Append("px;");
            sb.Append("color:").Append(color).Append(';');

            return sb.ToString();
        }
    }
}
