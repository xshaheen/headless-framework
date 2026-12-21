// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>
/// The rendered HTML markup and automatically derived plain-text fallback for an email template.
/// </summary>
[PublicAPI]
public sealed record RenderedEmail
{
    /// <summary>Gets the rendered HTML email body.</summary>
    public required string Html { get; init; }

    /// <summary>Gets the plain-text email body derived from <see cref="Html"/>.</summary>
    public required string PlainText { get; init; }
}
