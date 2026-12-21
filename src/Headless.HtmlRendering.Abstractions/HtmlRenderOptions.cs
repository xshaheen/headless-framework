// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.HtmlRendering;

/// <summary>
/// Per-render options controlling the formatting and UI cultures applied while rendering a component.
/// </summary>
/// <remarks>
/// <para>Culture resolution rules:</para>
/// <list type="bullet">
///   <item>Both <see cref="Culture"/> and <see cref="UiCulture"/> unset: keeps the renderer's default or ambient cultures.</item>
///   <item><see cref="Culture"/> set and <see cref="UiCulture"/> unset: applies <see cref="Culture"/> to both formatting and UI.</item>
///   <item><see cref="UiCulture"/> set and <see cref="Culture"/> unset: applies <see cref="UiCulture"/> to UI only and keeps the ambient or default formatting culture.</item>
///   <item>Both set: applies each independently (for example Arabic RTL UI with <c>en-US</c> number formatting).</item>
/// </list>
/// </remarks>
[PublicAPI]
public sealed record HtmlRenderOptions
{
    /// <summary>
    /// Gets the formatting culture (numbers, dates, currencies). When <see langword="null"/>, keeps the ambient or
    /// configured default formatting culture.
    /// </summary>
    public CultureInfo? Culture { get; init; }

    /// <summary>
    /// Gets the UI culture (localized catalogs, <c>lang</c>, and <c>dir</c>). When <see langword="null"/>, defaults
    /// to <see cref="Culture"/> if set; otherwise keeps the ambient or configured default UI culture.
    /// </summary>
    public CultureInfo? UiCulture { get; init; }

    /// <summary>Creates options with the specified culture name (and optional distinct UI culture name).</summary>
    /// <param name="culture">A valid BCP-47 culture name such as <c>"ar-EG"</c> or <c>"en-US"</c>.</param>
    /// <param name="uiCulture">
    /// Optional distinct UI culture name. When <see langword="null"/>, <paramref name="culture"/> governs both
    /// formatting and UI.
    /// </param>
    /// <returns>A new <see cref="HtmlRenderOptions"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is empty or white space, or <paramref name="uiCulture"/> is empty or white space.</exception>
    /// <exception cref="CultureNotFoundException">Either culture name is not recognized by the runtime.</exception>
    public static HtmlRenderOptions ForCulture(string culture, string? uiCulture = null)
    {
        Argument.IsNotNullOrWhiteSpace(culture);

        if (uiCulture is not null)
        {
            Argument.IsNotNullOrWhiteSpace(uiCulture);
        }

        return new HtmlRenderOptions
        {
            Culture = CultureInfo.GetCultureInfo(culture),
            UiCulture = uiCulture is null ? null : CultureInfo.GetCultureInfo(uiCulture),
        };
    }

    /// <summary>Creates options with the specified <see cref="CultureInfo"/> (and optional distinct UI culture).</summary>
    /// <param name="culture">The formatting culture (and UI culture when <paramref name="uiCulture"/> is <see langword="null"/>).</param>
    /// <param name="uiCulture">Optional distinct UI culture.</param>
    /// <returns>A new <see cref="HtmlRenderOptions"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    public static HtmlRenderOptions ForCulture(CultureInfo culture, CultureInfo? uiCulture = null)
    {
        Argument.IsNotNull(culture);

        return new HtmlRenderOptions { Culture = culture, UiCulture = uiCulture };
    }
}
