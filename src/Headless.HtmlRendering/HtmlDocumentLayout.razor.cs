// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Minimal RTL/LTR-aware HTML5 document shell that automatically sets <c>lang</c> and <c>dir</c> from the active
/// <see cref="HtmlRenderContext"/>.
/// </summary>
[PublicAPI]
public sealed partial class HtmlDocumentLayout : HtmlComponentBase
{
    /// <summary>Gets or sets the HTML document <c>&lt;title&gt;</c>.</summary>
    [Parameter]
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets an explicit BCP-47 language tag overriding <see cref="HtmlComponentBase.Language"/>.
    /// </summary>
    [Parameter]
    public string? Lang { get; set; }

    /// <summary>
    /// Gets or sets an explicit text direction (<c>"rtl"</c>, <c>"ltr"</c>, or <c>"auto"</c>) overriding
    /// <see cref="HtmlComponentBase.Direction"/>.
    /// </summary>
    [Parameter]
    public string? Dir { get; set; }

    /// <summary>Gets or sets optional extra content rendered inside <c>&lt;head&gt;</c>.</summary>
    [Parameter]
    public RenderFragment? HeadContent { get; set; }

    /// <summary>Gets or sets the document body markup.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    private string? ResolvedLang
    {
        get
        {
            var value = string.IsNullOrWhiteSpace(Lang) ? Language : Lang;

            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private string ResolvedDirection => HtmlRenderingGuards.ValidateDirection(Dir, Direction, nameof(Dir));
}
