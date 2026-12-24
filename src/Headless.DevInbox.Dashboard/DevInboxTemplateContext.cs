// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.HtmlRendering;

namespace Headless.DevInbox.Dashboard;

/// <summary>
/// Contextual values passed to template sample-model, subject, and plain-text factories while rendering a preview in
/// the Dev inbox dashboard.
/// </summary>
[PublicAPI]
public sealed record DevInboxTemplateContext
{
    /// <summary>Gets the scoped service provider for the preview request.</summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>Gets the active formatting culture for numbers, dates, and currencies.</summary>
    public required CultureInfo Culture { get; init; }

    /// <summary>Gets the active UI culture for localized catalogs, <c>lang</c>, and text direction.</summary>
    public required CultureInfo UiCulture { get; init; }

    /// <summary>Gets whether <see cref="UiCulture"/> writes right-to-left.</summary>
    public bool IsRightToLeft => UiCulture.TextInfo.IsRightToLeft;

    /// <summary>Gets the <see cref="HtmlRenderOptions"/> applied to <see cref="IHtmlRenderer"/>.</summary>
    public required HtmlRenderOptions RenderOptions { get; init; }
}
