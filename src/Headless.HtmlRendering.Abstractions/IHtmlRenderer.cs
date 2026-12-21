// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Renders typed Razor components into HTML strings without requiring a web host.
/// </summary>
/// <remarks>
/// Implementations are safe to register as singletons and invoke concurrently across threads and cultures.
/// Application callers typically use the extension methods in <see cref="HtmlRendererExtensions"/> to pass a
/// strongly-typed model or default <see cref="HtmlRenderOptions"/> and <see cref="CancellationToken"/>.
/// </remarks>
[PublicAPI]
public interface IHtmlRenderer
{
    /// <summary>
    /// Renders <typeparamref name="TComponent"/> to an HTML string using the supplied parameters and render options.
    /// </summary>
    /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
    /// <param name="parameters">
    /// Optional component parameters keyed by parameter property name, or <see langword="null"/> when the component
    /// takes no parameters.
    /// </param>
    /// <param name="options">
    /// Optional per-render settings such as explicit formatting and UI cultures, or <see langword="null"/> to use
    /// the renderer's default culture policy.
    /// </param>
    /// <param name="cancellationToken">
    /// A token checked before rendering starts and cascaded through <see cref="HtmlRenderContext.CancellationToken"/>.
    /// </param>
    /// <returns>The rendered HTML markup.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    ValueTask<string> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters,
        HtmlRenderOptions? options,
        CancellationToken cancellationToken
    )
        where TComponent : IComponent;
}
