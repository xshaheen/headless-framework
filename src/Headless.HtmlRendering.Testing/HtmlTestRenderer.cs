// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.HtmlRendering.Razor;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.HtmlRendering.Testing;

/// <summary>
/// Self-contained <see cref="IHtmlRenderer"/> for unit and snapshot tests. Builds an isolated DI container with
/// <c>UseRazor()</c>, optional service registrations, and optional <see cref="RazorHtmlRenderingOptions"/> overrides,
/// requiring no ASP.NET Core host or test-framework coupling.
/// </summary>
[PublicAPI]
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
    /// Optional callback to customize <see cref="RazorHtmlRenderingOptions"/> (for example a custom
    /// <see cref="System.Text.Encodings.Web.HtmlEncoder"/> or <see cref="RazorHtmlRenderingOptions.DefaultCulture"/>).
    /// </param>
    public HtmlTestRenderer(
        Action<IServiceCollection>? configureServices = null,
        Action<RazorHtmlRenderingOptions>? configureOptions = null
    )
    {
        var services = new ServiceCollection();
        services.AddHeadlessHtmlRendering(setup =>
        {
            if (configureOptions is not null)
            {
                setup.UseRazor(configureOptions);
            }
            else
            {
                setup.UseRazor();
            }
        });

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
[PublicAPI]
public static class HtmlSnapshotNormalizer
{
    /// <summary>
    /// Converts CRLF/CR line endings to LF, trims trailing horizontal white space on each line, collapses consecutive
    /// empty lines, and trims leading and trailing blank lines.
    /// </summary>
    /// <param name="html">The rendered HTML string to normalize.</param>
    /// <returns>The normalized HTML string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    [Pure]
    public static string Normalize(string html)
    {
        Argument.IsNotNull(html);

        if (html.Length == 0)
        {
            return string.Empty;
        }

        var normalizedLineEndings = html.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = normalizedLineEndings.Split('\n');
        var output = new List<string>(rawLines.Length);
        var previousBlank = true;

        foreach (var rawLine in rawLines)
        {
            var trimmedEnd = rawLine.TrimEnd(' ', '\t');
            var isBlank = trimmedEnd.Length == 0;

            if (isBlank)
            {
                if (!previousBlank)
                {
                    output.Add(string.Empty);
                    previousBlank = true;
                }

                continue;
            }

            output.Add(trimmedEnd);
            previousBlank = false;
        }

        while (output.Count > 0 && output[^1].Length == 0)
        {
            output.RemoveAt(output.Count - 1);
        }

        return string.Join('\n', output);
    }
}
