// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.DevInbox.Dashboard;

/// <summary>
/// A selectable culture preset for rendering Razor templates in the Dev inbox dashboard, controlling formatting and
/// optionally a distinct UI culture (<c>lang</c>, <c>dir</c>, and localized catalogs).
/// </summary>
[PublicAPI]
public sealed record DevInboxTemplateCulture
{
    /// <summary>
    /// Gets the BCP-47 formatting culture name (for example <c>"en-US"</c> or <c>"ar-EG"</c>) used for numbers,
    /// dates, and currencies.
    /// </summary>
    public required string Culture { get; init; }

    /// <summary>
    /// Gets an optional distinct BCP-47 UI culture name controlling <c>lang</c>, <c>dir</c>, and localized catalogs.
    /// When <see langword="null"/>, <see cref="Culture"/> governs both formatting and UI.
    /// </summary>
    public string? UiCulture { get; init; }

    /// <summary>
    /// Gets an optional display label shown in the dashboard's culture switcher. When <see langword="null"/>, the
    /// dashboard labels the preset from its effective culture name.
    /// </summary>
    public string? Label { get; init; }
}
