// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using FluentValidation;

namespace Headless.HtmlRendering.Razor;

/// <summary>Options that configure the Razor <see cref="IHtmlRenderer"/> provider.</summary>
[PublicAPI]
public sealed class RazorHtmlRenderingOptions
{
    /// <summary>
    /// Gets or sets the <see cref="System.Text.Encodings.Web.HtmlEncoder"/> used when rendering dynamic text nodes.
    /// When <see langword="null"/> (the default), the renderer uses an encoder configured with
    /// <see cref="System.Text.Unicode.UnicodeRanges.All"/> so Arabic and other non-ASCII scripts emit clean UTF-8
    /// instead of numeric HTML entities while still escaping HTML-significant characters (<c>&lt;</c>, <c>&gt;</c>,
    /// <c>&amp;</c>, <c>"</c>, <c>'</c>).
    /// </summary>
    public HtmlEncoder? HtmlEncoder { get; set; }

    /// <summary>
    /// Gets or sets an optional fallback BCP-47 culture name (for example <c>"ar-EG"</c> or <c>"en-US"</c>) used
    /// whenever <see cref="HtmlRenderOptions.Culture"/> or <see cref="HtmlRenderOptions.UiCulture"/> is omitted on a
    /// render call. Leave <see langword="null"/> (the default) to follow the ambient
    /// <see cref="CultureInfo.CurrentCulture"/> and <see cref="CultureInfo.CurrentUICulture"/>.
    /// </summary>
    public string? DefaultCulture { get; set; }
}

internal sealed class RazorHtmlRenderingOptionsValidator : AbstractValidator<RazorHtmlRenderingOptions>
{
    public RazorHtmlRenderingOptionsValidator()
    {
        RuleFor(x => x.DefaultCulture)
            .Must(CultureHelper.IsValidCultureCode)
            .When(x => x.DefaultCulture is not null)
            .WithMessage("'{PropertyValue}' is not a valid culture code.");
    }
}
