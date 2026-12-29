// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// A single label/value row inside an <see cref="EmailKeyValueList"/>, with automatic RTL/LTR start-and-end
/// physical alignment, optional emphasis styling for totals, and optional LTR isolation for codes or amounts.
/// </summary>
public sealed partial class EmailKeyValueRow : HtmlComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    [CascadingParameter]
    private EmailDirectionScope? DirectionScope { get; set; }

    /// <summary>Gets or sets the row label text.</summary>
    [Parameter]
    [EditorRequired]
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the row value text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Value { get; set; }

    /// <summary>Gets or sets optional rich value content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets whether the row uses bold primary-color typography (for example a summary total row).
    /// </summary>
    [Parameter]
    public bool Emphasize { get; set; }

    /// <summary>
    /// Gets or sets whether a subtle bottom border separates this row from the next row. Set to
    /// <see langword="false"/> on the final row. Defaults to <see langword="true"/>.
    /// </summary>
    [Parameter]
    public bool ShowDivider { get; set; } = true;

    /// <summary>
    /// Gets or sets whether <see cref="Value"/> is wrapped in an email-safe LTR isolation span so invoice numbers,
    /// phone numbers, or signed amounts stay readable inside RTL prose.
    /// </summary>
    [Parameter]
    public bool ValueLtr { get; set; }

    /// <summary>Gets or sets an optional CSS width for the label cell (for example <c>"40%"</c>).</summary>
    [Parameter]
    public string? LabelWidth { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding
    /// <see cref="HtmlComponentBase.Direction"/>.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection =>
        HtmlRenderingGuards.ValidateDirection(Dir, DirectionScope?.Direction ?? Direction, nameof(Dir));

    private bool ResolvedIsAuto => string.Equals(ResolvedDirection, "auto", StringComparison.OrdinalIgnoreCase);

    private bool ResolvedIsRtl => string.Equals(ResolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase);

    private string? LabelAlign =>
        ResolvedIsAuto ? null
        : ResolvedIsRtl ? "right"
        : "left";

    private string? ValueAlign =>
        ResolvedIsAuto ? null
        : ResolvedIsRtl ? "left"
        : "right";

    private string? ResolvedLabelWidth =>
        string.IsNullOrWhiteSpace(LabelWidth)
            ? null
            : HtmlRenderingGuards.ValidateCssValue(LabelWidth, nameof(LabelWidth));

    private string LabelCellStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var color = HtmlRenderingGuards.ValidateCssValue(
                Emphasize ? theme.TextColor : theme.MutedTextColor,
                Emphasize ? nameof(EmailLayoutTheme.TextColor) : nameof(EmailLayoutTheme.MutedTextColor)
            );
            var sb = new StringBuilder();
            sb.Append("padding:10px 14px;font-family:").Append(fontFamily).Append(';');
            sb.Append("color:").Append(color).Append(';');
            sb.Append("font-size:14px;line-height:1.5;");
            sb.Append("font-weight:").Append(Emphasize ? "700" : "400").Append(';');
            sb.Append(HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, LabelAlign));

            if (ShowDivider)
            {
                var border = HtmlRenderingGuards.ValidateCssValue(
                    theme.BorderColor,
                    nameof(EmailLayoutTheme.BorderColor)
                );
                sb.Append("border-bottom:1px solid ").Append(border).Append(';');
            }

            if (ResolvedLabelWidth is not null)
            {
                sb.Append("width:").Append(ResolvedLabelWidth).Append(';');
            }

            return sb.ToString();
        }
    }

    private string ValueCellStyle
    {
        get
        {
            var theme = Theme ?? EmailLayoutTheme.Default;
            var fontFamily = HtmlRenderingGuards.ValidateCssValue(
                theme.FontFamily,
                nameof(EmailLayoutTheme.FontFamily)
            );
            var color = HtmlRenderingGuards.ValidateCssValue(theme.TextColor, nameof(EmailLayoutTheme.TextColor));
            var sb = new StringBuilder();
            sb.Append("padding:10px 14px;font-family:").Append(fontFamily).Append(';');
            sb.Append("color:").Append(color).Append(';');
            sb.Append("font-size:14px;line-height:1.5;");
            sb.Append("font-weight:").Append(Emphasize ? "700" : "600").Append(';');
            sb.Append(HtmlRenderingGuards.FormatDirectionAndAlignCss(ResolvedDirection, ValueAlign));

            if (ShowDivider)
            {
                var border = HtmlRenderingGuards.ValidateCssValue(
                    theme.BorderColor,
                    nameof(EmailLayoutTheme.BorderColor)
                );
                sb.Append("border-bottom:1px solid ").Append(border).Append(';');
            }

            return sb.ToString();
        }
    }
}
