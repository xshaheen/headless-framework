// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe horizontal presentation table row for composing side-by-side <see cref="EmailColumn"/> cells.
/// </summary>
[PublicAPI]
public sealed partial class EmailRow : HtmlComponentBase
{
    /// <summary>Gets or sets the <see cref="EmailColumn"/> cells inside this row.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Gets or sets the vertical margin above and below the row in pixels. Defaults to <c>0</c>.</summary>
    [Parameter]
    public int VerticalMarginPx { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding
    /// <see cref="HtmlComponentBase.Direction"/>.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));

    private string ResolvedVerticalMarginPx =>
        HtmlRenderingGuards.FormatNonNegativePx(VerticalMarginPx, nameof(VerticalMarginPx));
}
