// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe table cell rendered inside an <see cref="EmailRow"/>.
/// </summary>
[PublicAPI]
public sealed partial class EmailColumn : HtmlComponentBase
{
    /// <summary>Gets or sets the column body content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets an optional width (for example <c>"50%"</c> or <c>"200px"</c>).</summary>
    [Parameter]
    public string? Width { get; set; }

    /// <summary>
    /// Gets or sets the horizontal alignment (<c>"left"</c>, <c>"center"</c>, or <c>"right"</c>). Defaults to
    /// <c>"right"</c> in RTL cultures and <c>"left"</c> in LTR cultures.
    /// </summary>
    [Parameter]
    public string? Align { get; set; }

    /// <summary>Gets or sets the vertical alignment (<c>"top"</c>, <c>"middle"</c>, or <c>"bottom"</c>). Defaults to <c>"top"</c>.</summary>
    [Parameter]
    public string VerticalAlign { get; set; } = "top";

    /// <summary>Gets or sets the inner cell padding in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int PaddingPx { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding
    /// <see cref="HtmlComponentBase.Direction"/>.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));

    private bool ResolvedIsRtl => string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase);

    private string ResolvedAlign => HtmlRenderingGuards.ValidateEmailAlign(Align, ResolvedIsRtl, nameof(Align));

    private string ResolvedVerticalAlign =>
        HtmlRenderingGuards.ValidateVerticalAlign(VerticalAlign, nameof(VerticalAlign));

    private string? ResolvedWidth =>
        string.IsNullOrWhiteSpace(Width) ? null : HtmlRenderingGuards.ValidateCssValue(Width, nameof(Width));

    private string CellStyle
    {
        get
        {
            var padding = HtmlRenderingGuards.FormatNonNegativePx(PaddingPx, nameof(PaddingPx));
            var sb = new StringBuilder();
            sb.Append("padding:").Append(padding).Append("px;");
            sb.Append("vertical-align:").Append(ResolvedVerticalAlign).Append(';');
            sb.Append("direction:").Append(ResolvedDirection).Append(';');
            sb.Append("text-align:").Append(ResolvedAlign).Append(';');

            if (ResolvedWidth is not null)
            {
                sb.Append("width:").Append(ResolvedWidth).Append(';');
            }

            return sb.ToString();
        }
    }
}
