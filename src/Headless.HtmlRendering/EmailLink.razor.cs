// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Email-safe inline hyperlink with validated <see cref="Href"/> scheme and cascaded
/// <see cref="EmailLayoutTheme.AccentColor"/> default styling.
/// </summary>
[PublicAPI]
public sealed partial class EmailLink : ComponentBase
{
    [CascadingParameter]
    private EmailLayoutTheme? Theme { get; set; }

    /// <summary>
    /// Gets or sets the destination URL. Must be a valid <c>http</c>, <c>https</c>, <c>mailto</c>, or <c>tel</c> URI,
    /// or a <c>#</c> fragment.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string Href { get; set; } = string.Empty;

    /// <summary>Gets or sets the link label text when <see cref="ChildContent"/> is not provided.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets optional rich link content.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets the link text color. Defaults to the cascaded <see cref="EmailLayoutTheme.AccentColor"/>.
    /// </summary>
    [Parameter]
    public string? Color { get; set; }

    /// <summary>Gets or sets whether the link is underlined. Defaults to <see langword="true"/>.</summary>
    [Parameter]
    public bool Underline { get; set; } = true;

    private string ResolvedHref => HtmlRenderingGuards.ValidateHref(Href, nameof(Href));

    private string ResolvedColor =>
        HtmlRenderingGuards.ValidateCssValue(
            Color ?? Theme?.AccentColor ?? EmailLayoutTheme.Default.AccentColor,
            nameof(Color)
        );

    private string TextDecoration => Underline ? "underline" : "none";
}
