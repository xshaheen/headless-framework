// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.HtmlRendering.Internal;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.HtmlRendering.Testing;

/// <summary>
/// Self-contained <see cref="IHtmlRenderer"/> for unit and snapshot tests. Builds an isolated DI container with
/// <c>AddHeadlessHtmlRendering()</c>, optional service registrations, and optional <see cref="HtmlRenderingOptions"/>
/// overrides, requiring no ASP.NET Core host or test-framework coupling.
/// </summary>
public sealed class HtmlTestRenderer : IHtmlRenderer, IAsyncDisposable, IDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly IHtmlRenderer _renderer;

    /// <summary>
    /// Creates a new <see cref="HtmlTestRenderer"/> with an isolated service provider.
    /// </summary>
    /// <param name="configureServices">
    /// Optional callback to register services that rendered components resolve via <c>@inject</c>.
    /// </param>
    /// <param name="configureOptions">
    /// Optional callback to customize <see cref="HtmlRenderingOptions"/> (for example a custom
    /// <see cref="System.Text.Encodings.Web.HtmlEncoder"/> or <see cref="HtmlRenderingOptions.DefaultCulture"/>).
    /// </param>
    public HtmlTestRenderer(
        Action<IServiceCollection>? configureServices = null,
        Action<HtmlRenderingOptions>? configureOptions = null
    )
    {
        var services = new ServiceCollection();

        if (configureOptions is not null)
        {
            services.AddHeadlessHtmlRendering(configureOptions);
        }
        else
        {
            services.AddHeadlessHtmlRendering();
        }

        configureServices?.Invoke(services);
        services.TryAddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.TryAddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        _serviceProvider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        _renderer = _serviceProvider.GetRequiredService<IHtmlRenderer>();
    }

    /// <inheritdoc />
    public ValueTask<string> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters,
        HtmlRenderOptions? options,
        CancellationToken cancellationToken
    )
        where TComponent : IComponent
    {
        return _renderer.RenderAsync<TComponent>(parameters, options, cancellationToken);
    }

    /// <summary>
    /// Renders <typeparamref name="TComponent"/> and normalizes line endings and blank lines via
    /// <see cref="HtmlSnapshotNormalizer.Normalize"/> for deterministic cross-platform snapshot assertions.
    /// </summary>
    /// <typeparam name="TComponent">The Razor template component type.</typeparam>
    /// <typeparam name="TModel">The model type passed to <typeparamref name="TComponent"/>.</typeparam>
    /// <param name="model">The model to render.</param>
    /// <param name="options">Optional culture and render settings.</param>
    /// <param name="cancellationToken">A token to cancel the render.</param>
    /// <returns>The normalized HTML markup.</returns>
    public async ValueTask<string> RenderSnapshotAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent,
        TModel
    >(TModel model, HtmlRenderOptions? options = null, CancellationToken cancellationToken = default)
        where TComponent : IHtmlTemplate<TModel>
    {
        var html = await _renderer
            .RenderAsync<TComponent, TModel>(model, options, cancellationToken)
            .ConfigureAwait(false);

        return HtmlSnapshotNormalizer.Normalize(html);
    }

    /// <summary>
    /// Renders a parameterless <typeparamref name="TComponent"/> and normalizes line endings and blank lines via
    /// <see cref="HtmlSnapshotNormalizer.Normalize"/> for deterministic cross-platform snapshot assertions.
    /// </summary>
    /// <typeparam name="TComponent">The Razor component type.</typeparam>
    /// <param name="options">Optional culture and render settings.</param>
    /// <param name="cancellationToken">A token to cancel the render.</param>
    /// <returns>The normalized HTML markup.</returns>
    public async ValueTask<string> RenderSnapshotAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
    >(HtmlRenderOptions? options = null, CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        var html = await _renderer.RenderAsync<TComponent>(options, cancellationToken).ConfigureAwait(false);

        return HtmlSnapshotNormalizer.Normalize(html);
    }

    /// <inheritdoc />
    public void Dispose() => _serviceProvider.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _serviceProvider.DisposeAsync();
}

/// <summary>
/// Normalizes rendered HTML strings for stable, OS-independent snapshot testing.
/// </summary>
public static class HtmlSnapshotNormalizer
{
    private struct ScanState
    {
        public int PreDepth { get; set; }

        public bool InTextarea { get; set; }

        public string? RawTextTag { get; set; }

        public bool InComment { get; set; }

        public bool InTag { get; set; }

        public string? CurrentOpenTag { get; set; }

        public char AttrQuote { get; set; }

        public readonly bool IsPreserved => PreDepth > 0 || InTextarea || AttrQuote != '\0';
    }

    /// <summary>
    /// Converts CRLF/CR line endings to LF, trims trailing horizontal white space on each line outside
    /// <c>&lt;pre&gt;</c>, <c>&lt;textarea&gt;</c>, and multiline quoted attributes, collapses consecutive empty
    /// lines outside those regions, and trims leading and trailing blank lines.
    /// </summary>
    /// <param name="html">The rendered HTML string to normalize.</param>
    /// <returns>The normalized HTML string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    public static string Normalize(string html)
    {
        Argument.IsNotNull(html);

        if (html.Length == 0)
        {
            return string.Empty;
        }

        var normalizedLineEndings = html.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = normalizedLineEndings.Split('\n');
        var output = new List<(string Text, bool Preserved)>(rawLines.Length);
        var state = default(ScanState);
        var previousBlank = true;

        foreach (var rawLine in rawLines)
        {
            var startedPreserved = state.IsPreserved;
            _AdvanceLine(rawLine, ref state);
            var endedPreserved = state.IsPreserved;

            if (startedPreserved || endedPreserved)
            {
                var lineText = endedPreserved ? rawLine : rawLine.TrimEnd(' ', '\t');
                output.Add((lineText, Preserved: true));
                previousBlank = false;
                continue;
            }

            var trimmedEnd = rawLine.TrimEnd(' ', '\t');
            var isBlank = trimmedEnd.Length == 0;

            if (isBlank)
            {
                if (!previousBlank)
                {
                    output.Add((string.Empty, Preserved: false));
                    previousBlank = true;
                }

                continue;
            }

            output.Add((trimmedEnd, Preserved: false));
            previousBlank = false;
        }

        while (output.Count > 0 && !output[^1].Preserved && output[^1].Text.Length == 0)
        {
            output.RemoveAt(output.Count - 1);
        }

        var lines = new string[output.Count];
        for (var i = 0; i < output.Count; i++)
        {
            lines[i] = output[i].Text;
        }

        return string.Join('\n', lines);
    }

    private static void _AdvanceLine(string line, ref ScanState state)
    {
        var i = 0;
        var length = line.Length;

        while (i < length)
        {
            if (state.InComment)
            {
                var (end, closerLength) = HtmlTokenizer.FindCommentEnd(line, i, i);
                if (end < 0)
                {
                    return;
                }

                state.InComment = false;
                i = end + closerLength;
                continue;
            }

            if (state.InTag)
            {
                var ch = line[i];
                if (state.AttrQuote != '\0')
                {
                    if (ch == state.AttrQuote)
                    {
                        state.AttrQuote = '\0';
                    }

                    i++;
                    continue;
                }

                if (ch is '"' or '\'')
                {
                    state.AttrQuote = ch;
                    i++;
                    continue;
                }

                if (ch == '>')
                {
                    var openTag = state.CurrentOpenTag;
                    state.InTag = false;
                    state.CurrentOpenTag = null;

                    if (openTag is "pre")
                    {
                        state.PreDepth++;
                    }
                    else if (openTag is "textarea")
                    {
                        state.InTextarea = true;
                    }
                    else if (openTag is "script" or "style")
                    {
                        state.RawTextTag = openTag;
                    }

                    i++;
                    continue;
                }

                i++;
                continue;
            }

            if (state.InTextarea)
            {
                var closeIdx = _FindCloseTag(line, i, "textarea");
                if (closeIdx < 0)
                {
                    return;
                }

                state.InTextarea = false;
                var gt = line.AsSpan(closeIdx).IndexOf('>');
                if (gt < 0)
                {
                    return;
                }

                i = closeIdx + gt + 1;
                continue;
            }

            if (state.RawTextTag is { } rawTag)
            {
                var closeIdx = _FindCloseTag(line, i, rawTag);
                if (closeIdx < 0)
                {
                    return;
                }

                state.RawTextTag = null;
                var gt = line.AsSpan(closeIdx).IndexOf('>');
                if (gt < 0)
                {
                    return;
                }

                i = closeIdx + gt + 1;
                continue;
            }

            var relLt = line.AsSpan(i).IndexOf('<');
            if (relLt < 0)
            {
                return;
            }

            i += relLt;

            if (i + 3 < length && line[i + 1] == '!' && line[i + 2] == '-' && line[i + 3] == '-')
            {
                var (end, closerLength) = HtmlTokenizer.FindCommentEnd(line, i + 2, i + 4);
                if (end < 0)
                {
                    state.InComment = true;
                    return;
                }

                i = end + closerLength;
                continue;
            }

            if (i + 1 < length && line[i + 1] == '/')
            {
                var nameStart = i + 2;
                if (nameStart < length && char.IsAsciiLetter(line[nameStart]))
                {
                    var nameEnd = nameStart;
                    while (
                        nameEnd < length
                        && (char.IsAsciiLetterOrDigit(line[nameEnd]) || line[nameEnd] is '-' or ':' or '_')
                    )
                    {
                        nameEnd++;
                    }

                    var tagName = line[nameStart..nameEnd].ToLowerInvariant();
                    if (tagName is "pre" && state.PreDepth > 0)
                    {
                        state.PreDepth--;
                    }

                    var gt = line.AsSpan(nameEnd).IndexOf('>');
                    if (gt < 0)
                    {
                        return;
                    }

                    i = nameEnd + gt + 1;
                    continue;
                }
            }

            if (i + 1 < length && char.IsAsciiLetter(line[i + 1]))
            {
                var nameStart = i + 1;
                var nameEnd = nameStart;
                while (
                    nameEnd < length && (char.IsAsciiLetterOrDigit(line[nameEnd]) || line[nameEnd] is '-' or ':' or '_')
                )
                {
                    nameEnd++;
                }

                state.CurrentOpenTag = line[nameStart..nameEnd].ToLowerInvariant();
                state.InTag = true;
                i = nameEnd;
                continue;
            }

            i++;
        }
    }

    private static int _FindCloseTag(string line, int startIndex, string tagName)
    {
        var search = startIndex;
        var length = line.Length;
        var tagLength = tagName.Length;

        while (search < length)
        {
            var lt = line.IndexOf("</", search, StringComparison.Ordinal);
            if (lt < 0)
            {
                return -1;
            }

            var nameStart = lt + 2;
            var nameEnd = nameStart + tagLength;
            if (
                nameEnd <= length
                && line.AsSpan(nameStart, tagLength).Equals(tagName.AsSpan(), StringComparison.OrdinalIgnoreCase)
                && (nameEnd == length || line[nameEnd] is '>' or '/' || char.IsWhiteSpace(line[nameEnd]))
            )
            {
                return lt;
            }

            search = lt + 2;
        }

        return -1;
    }
}
