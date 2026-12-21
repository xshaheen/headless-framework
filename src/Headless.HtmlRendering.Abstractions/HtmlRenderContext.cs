// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>
/// Immutable render-scoped metadata cascaded to every component rendered by <see cref="IHtmlRenderer"/>.
/// </summary>
[PublicAPI]
public sealed record HtmlRenderContext
{
    /// <summary>Gets the active formatting culture for this render.</summary>
    public required CultureInfo Culture { get; init; }

    /// <summary>Gets the active UI culture for this render.</summary>
    public required CultureInfo UiCulture { get; init; }

    /// <summary>Gets the cancellation token associated with this render.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>Gets the BCP-47 language tag derived from <see cref="UiCulture"/> (for example <c>"ar-EG"</c>).</summary>
    public string Language => UiCulture.Name;

    /// <summary>Gets whether <see cref="UiCulture"/> writes right-to-left.</summary>
    public bool IsRightToLeft => UiCulture.TextInfo.IsRightToLeft;

    /// <summary>Gets <c>"rtl"</c> when <see cref="IsRightToLeft"/> is <see langword="true"/>; otherwise <c>"ltr"</c>.</summary>
    public string Direction => IsRightToLeft ? "rtl" : "ltr";
}
