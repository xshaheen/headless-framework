// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>
/// Options controlling how <see cref="HtmlPlainText.Convert"/> derives plain text from rendered HTML.
/// </summary>
[PublicAPI]
public sealed record HtmlPlainTextOptions
{
    /// <summary>Gets the shared default plain-text conversion options.</summary>
    public static HtmlPlainTextOptions Default { get; } = new();

    /// <summary>
    /// Gets whether hyperlinks append their destination URL in <c>Label (url)</c> form when the visible anchor text
    /// differs from the destination URL. Fragment-only (<c>#...</c>) links are always omitted. Defaults to
    /// <see langword="true"/>.
    /// </summary>
    public bool PreserveLinks { get; init; } = true;

    /// <summary>
    /// Gets whether non-empty <c>&lt;img alt="..."&gt;</c> text is emitted into the plain-text output. Defaults to
    /// <see langword="false"/> so decorative or logo images do not clutter plain-text emails.
    /// </summary>
    public bool IncludeImageAltText { get; init; }

    /// <summary>
    /// Gets the horizontal rule text emitted for <c>&lt;hr&gt;</c> elements. Set to <see cref="string.Empty"/> to
    /// omit divider lines. Defaults to 40 hyphens (<c>"----------------------------------------"</c>).
    /// </summary>
    public string DividerText { get; init; } = "----------------------------------------";
}
