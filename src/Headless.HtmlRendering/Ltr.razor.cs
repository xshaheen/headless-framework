// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Isolates left-to-right tokens (such as phone numbers, invoice codes, negative amounts, dates, or URLs) inside
/// right-to-left prose so bidirectional reordering does not reverse punctuation or signs.
/// </summary>
[PublicAPI]
public sealed partial class Ltr : ComponentBase
{
    /// <summary>Gets or sets plain text to isolate when <see cref="ChildContent"/> is not supplied.</summary>
    [Parameter]
    public string? Text { get; set; }

    /// <summary>Gets or sets rich content to isolate.</summary>
    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>
    /// Gets or sets whether to emit an inline-styled <c>&lt;span dir="ltr" style="direction:ltr;unicode-bidi:isolate;"&gt;</c>
    /// for email clients that do not recognize HTML5 <c>&lt;bdi&gt;</c>. Defaults to <see langword="false"/>, which
    /// emits <c>&lt;bdi dir="ltr"&gt;</c>.
    /// </summary>
    [Parameter]
    public bool EmailSafe { get; set; }
}
