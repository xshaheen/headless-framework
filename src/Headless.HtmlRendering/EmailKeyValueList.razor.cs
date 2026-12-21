// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe key-value summary table container for structured transactional details such as invoice totals,
/// receipt breakdowns, or account metadata. Compose with <see cref="EmailKeyValueRow"/> children.
/// </summary>
[PublicAPI]
public sealed partial class EmailKeyValueList : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>Gets or sets the <see cref="EmailKeyValueRow"/> rows inside this list.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets an optional background color for the list container.</summary>
    [Parameter]
    public string? BackgroundColor { get; set; }

    /// <summary>
    /// Gets or sets the outer border color. Defaults to the cascaded <see cref="EmailLayoutTheme.BorderColor"/>.
    /// </summary>
    [Parameter]
    public string? BorderColor { get; set; }

    /// <summary>Gets or sets the corner radius in pixels. Defaults to <c>6</c>.</summary>
    [Parameter]
    public int BorderRadiusPx { get; set; } = 6;

    /// <summary>Gets or sets the vertical margin above and below the table in pixels. Defaults to <c>16</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; } = 16;

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding and
    /// cascading to nested <see cref="EmailKeyValueRow"/> children.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private EmailDirectionScope? ChildDirectionScope =>
        string.IsNullOrWhiteSpace(Dir) ? null : new EmailDirectionScope(ResolvedDirection);

    private string TableStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var borderColor = HtmlRenderingGuards.ValidateCssValue(
                BorderColor ?? theme.BorderColor,
                nameof(BorderColor)
            );
            var margin = HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));
            var radius = HtmlRenderingGuards.FormatNonNegativePx(BorderRadiusPx, nameof(BorderRadiusPx));

            var sb = new StringBuilder();
            sb.Append("margin:").Append(margin).Append("px 0;width:100%;");

            if (!string.IsNullOrWhiteSpace(BackgroundColor))
            {
                var bg = HtmlRenderingGuards.ValidateCssValue(BackgroundColor, nameof(BackgroundColor));
                sb.Append("background-color:").Append(bg).Append(';');
            }

            sb.Append("border:1px solid ").Append(borderColor).Append(';');
            if (BorderRadiusPx > 0)
            {
                sb.Append("border-radius:").Append(radius).Append("px;border-collapse:separate;");
            }

            return sb.ToString();
        }
    }
}
