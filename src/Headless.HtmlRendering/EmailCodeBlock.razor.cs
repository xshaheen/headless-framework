// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe monospace callout block for one-time passcodes (OTP), verification codes, or recovery tokens.
/// Always isolates the code payload as left-to-right (<c>dir="ltr"</c>) so digits and tokens stay in order inside
/// right-to-left Arabic emails.
/// </summary>
[PublicAPI]
public sealed partial class EmailCodeBlock : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>Gets or sets the code text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Code { get; set; }

    /// <summary>Gets or sets optional rich code content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets an optional localized caption displayed above the code in the document direction.</summary>
    [Parameter]
    public string? Label { get; set; }

    /// <summary>Gets or sets the letter spacing in pixels. Defaults to <c>4</c> for OTP readability; use <c>0</c> for long tokens.</summary>
    [Parameter]
    public int LetterSpacingPx { get; set; } = 4;

    /// <summary>Gets or sets the code font size in pixels. Defaults to <c>24</c>.</summary>
    [Parameter]
    public int FontSizePx { get; set; } = 24;

    /// <summary>
    /// Gets or sets the container background color. Defaults to the cascaded <see cref="EmailLayoutTheme.BackgroundColor"/>.
    /// </summary>
    [Parameter]
    public string? BackgroundColor { get; set; }

    /// <summary>
    /// Gets or sets the container border color. Defaults to the cascaded <see cref="EmailLayoutTheme.BorderColor"/>.
    /// </summary>
    [Parameter]
    public string? BorderColor { get; set; }

    /// <summary>
    /// Gets or sets the code text color. Defaults to the cascaded <see cref="EmailLayoutTheme.TextColor"/>.
    /// </summary>
    [Parameter]
    public string? TextColor { get; set; }

    /// <summary>Gets or sets the corner radius in pixels. Defaults to <c>6</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; } = 6;

    /// <summary>Gets or sets the vertical margin above and below the block in pixels. Defaults to <c>16</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; } = 16;

    /// <summary>Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). Defaults to <c>"center"</c>.</summary>
    [Parameter]
    public string Align { get; set; } = "center";

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) for the container and
    /// optional <see cref="Label"/>. The code itself is always isolated LTR.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private string? ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedDirection, nameof(Align));

    private string CellStyle =>
        $"padding:16px 20px;{HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, ResolvedAlign)}";

    private string TableStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var bg = HtmlRenderingGuards.ValidateCssValue(
                BackgroundColor ?? theme.BackgroundColor,
                nameof(BackgroundColor)
            );
            var border = HtmlRenderingGuards.ValidateCssValue(BorderColor ?? theme.BorderColor, nameof(BorderColor));
            var margin = HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));
            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));

            return $"margin:{margin}px 0;width:100%;background-color:{bg};border:1px solid {border};border-radius:{radius}px;border-collapse:separate;";
        }
    }

    private string LabelStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var color = HtmlRenderingGuards.ValidateCssValue(
                theme.MutedTextColor,
                nameof(EmailLayoutTheme.MutedTextColor)
            );

            return $"margin:0 0 8px 0;font-family:{fontFamily};color:{color};font-size:12px;font-weight:600;line-height:1.4;{HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, ResolvedAlign)}";
        }
    }

    private string CodeStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var color = HtmlRenderingGuards.ValidateCssValue(TextColor ?? theme.TextColor, nameof(TextColor));
            var monospace = HtmlRenderingGuards.ValidateCssValue(
                theme.MonospaceFontFamily,
                nameof(EmailLayoutTheme.MonospaceFontFamily)
            );
            var fontSize = HtmlRenderingGuards.FormatPositivePx(FontSizePx, nameof(FontSizePx));
            var letterSpacing = HtmlRenderingGuards.FormatNonNegativePx(LetterSpacingPx, nameof(LetterSpacingPx));

            return $"display:inline-block;direction:ltr;unicode-bidi:isolate;font-family:{monospace};font-size:{fontSize}px;font-weight:700;line-height:1.3;letter-spacing:{letterSpacing}px;color:{color};";
        }
    }
}
