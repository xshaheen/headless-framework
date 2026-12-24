// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.HtmlRendering.Testing;

/// <summary>
/// Options controlling which checks <see cref="EmailCompatibilityValidator.Validate"/> enforces.
/// </summary>
[PublicAPI]
public sealed record EmailCompatibilityOptions
{
    /// <summary>Gets the shared default compatibility validation options.</summary>
    public static EmailCompatibilityOptions Default { get; } = new();

    /// <summary>
    /// Gets the maximum permitted UTF-8 byte length of the rendered HTML before raising an error (<c>EMAIL001</c>).
    /// Defaults to 102 KiB (<c>104_448</c> bytes), matching Gmail's message clipping threshold. Set to <c>0</c> to
    /// disable the limit.
    /// </summary>
    public int MaxHtmlBytes { get; init; } = 102 * 1024;

    /// <summary>
    /// Gets the UTF-8 byte threshold above which a warning (<c>EMAIL002</c>) is emitted as the message approaches
    /// <see cref="MaxHtmlBytes"/>. Defaults to 90 KiB (<c>92_160</c> bytes). Set to <c>0</c> to disable.
    /// </summary>
    public int WarnHtmlBytes { get; init; } = 90 * 1024;

    /// <summary>
    /// Gets whether full HTML documents (containing an <c>&lt;html&gt;</c> tag) must declare a valid <c>dir</c>
    /// attribute (<c>"ltr"</c>, <c>"rtl"</c>, or <c>"auto"</c>). Defaults to <see langword="true"/>.
    /// </summary>
    public bool RequireDocumentDirection { get; init; } = true;

    /// <summary>
    /// Gets whether full HTML documents (containing an <c>&lt;html&gt;</c> tag) must declare a non-empty <c>lang</c>
    /// attribute. Defaults to <see langword="true"/>.
    /// </summary>
    public bool RequireDocumentLanguage { get; init; } = true;

    /// <summary>
    /// Gets whether every <c>&lt;img&gt;</c> element must declare an <c>alt</c> attribute (empty <c>alt=""</c> is
    /// allowed for decorative images). Defaults to <see langword="true"/>.
    /// </summary>
    public bool RequireImageAlt { get; init; } = true;

    /// <summary>
    /// Gets whether insecure <c>http://</c> links and image URLs are allowed without emitting a warning
    /// (<c>EMAIL006</c>). Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowHttpUrls { get; init; }

    /// <summary>
    /// Gets an optional set of rule codes (for example <c>"EMAIL011"</c>) to suppress for a specific test.
    /// </summary>
    public IReadOnlySet<string>? IgnoredCodes { get; init; }
}

/// <summary>
/// Severity level for an issue reported by <see cref="EmailCompatibilityValidator"/>.
/// </summary>
[PublicAPI]
public enum EmailCompatibilitySeverity
{
    /// <summary>A portability or accessibility warning that may degrade rendering in some email clients.</summary>
    Warning = 0,

    /// <summary>A compatibility or security error that breaks rendering or clips/blocks the message in major clients.</summary>
    Error = 1,
}

/// <summary>
/// A single compatibility finding reported by <see cref="EmailCompatibilityValidator.Validate"/>.
/// </summary>
[PublicAPI]
public sealed record EmailCompatibilityIssue
{
    /// <summary>Gets the stable rule code (for example <c>"EMAIL001"</c>).</summary>
    public required string Code { get; init; }

    /// <summary>Gets the severity of the issue.</summary>
    public required EmailCompatibilitySeverity Severity { get; init; }

    /// <summary>Gets a human-readable explanation of the compatibility defect.</summary>
    public required string Message { get; init; }

    /// <summary>Gets the optional 1-based line number in the HTML input where the issue was detected.</summary>
    public int? Line { get; init; }

    /// <summary>Gets an optional short excerpt showing the offending construct.</summary>
    public string? Snippet { get; init; }
}
