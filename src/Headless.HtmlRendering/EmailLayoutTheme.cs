// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering;

/// <summary>
/// Visual theme tokens applied inline by <see cref="EmailDocumentLayout"/> for broad email-client compatibility.
/// </summary>
[PublicAPI]
public sealed record EmailLayoutTheme
{
    /// <summary>Gets the shared default neutral theme.</summary>
    public static EmailLayoutTheme Default { get; } = new();

    /// <summary>Gets the outer canvas background color. Defaults to <c>"#f4f5f7"</c>.</summary>
    public string BackgroundColor { get; init; } = "#f4f5f7";

    /// <summary>Gets the main card surface background color. Defaults to <c>"#ffffff"</c>.</summary>
    public string SurfaceColor { get; init; } = "#ffffff";

    /// <summary>Gets the primary body text color. Defaults to <c>"#1f2937"</c>.</summary>
    public string TextColor { get; init; } = "#1f2937";

    /// <summary>Gets the muted secondary/footer text color. Defaults to <c>"#6b7280"</c>.</summary>
    public string MutedTextColor { get; init; } = "#6b7280";

    /// <summary>Gets the border and divider color. Defaults to <c>"#e5e7eb"</c>.</summary>
    public string BorderColor { get; init; } = "#e5e7eb";

    /// <summary>Gets the brand accent color used for header accents or call-to-action controls. Defaults to <c>"#2563eb"</c>.</summary>
    public string AccentColor { get; init; } = "#2563eb";

    /// <summary>Gets the text color used on top of <see cref="AccentColor"/> controls such as primary buttons. Defaults to <c>"#ffffff"</c>.</summary>
    public string AccentTextColor { get; init; } = "#ffffff";

    /// <summary>Gets the CSS font stack applied inline to text cells. Includes Arabic-capable system fonts.</summary>
    public string FontFamily { get; init; } =
        "-apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, 'Noto Sans Arabic', Tahoma, Arial, sans-serif";

    /// <summary>Gets the CSS monospace font stack applied to <see cref="EmailCodeBlock"/> and <see cref="EmailCodeInline"/>.</summary>
    public string MonospaceFontFamily { get; init; } =
        "ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, 'Liberation Mono', 'Courier New', monospace";

    /// <summary>Gets the maximum width of the centered email card in pixels. Defaults to <c>600</c>.</summary>
    public int MaxWidthPx { get; init; } = 600;

    /// <summary>Gets the border radius of the email card in pixels. Defaults to <c>8</c>.</summary>
    public int BorderRadiusPx { get; init; } = 8;

    /// <summary>Gets the inner content padding of the email card in pixels. Defaults to <c>24</c>.</summary>
    public int ContentPaddingPx { get; init; } = 24;
}
