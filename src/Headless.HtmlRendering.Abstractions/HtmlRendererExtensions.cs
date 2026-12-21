// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Application-facing extension methods over <see cref="IHtmlRenderer"/> providing typed model binding and default
/// parameter overloads.
/// </summary>
[PublicAPI]
public static class HtmlRendererExtensions
{
    extension(IHtmlRenderer renderer)
    {
        /// <summary>Renders a parameterless Razor component to HTML.</summary>
        /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
        /// <param name="options">Optional culture and render settings.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>The rendered HTML markup.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> is <see langword="null"/>.</exception>
        public ValueTask<string> RenderAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
        >(HtmlRenderOptions? options = null, CancellationToken cancellationToken = default)
            where TComponent : IComponent
        {
            Argument.IsNotNull(renderer);

            return renderer.RenderAsync<TComponent>(parameters: null, options, cancellationToken);
        }

        /// <summary>
        /// Renders a strongly-typed <see cref="IHtmlTemplate{TModel}"/> component with <paramref name="model"/>.
        /// </summary>
        /// <typeparam name="TComponent">The Razor template component type.</typeparam>
        /// <typeparam name="TModel">The model type expected by <typeparamref name="TComponent"/>.</typeparam>
        /// <param name="model">The model passed to the component's <c>Model</c> parameter.</param>
        /// <param name="options">Optional culture and render settings.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>The rendered HTML markup.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> is <see langword="null"/>.</exception>
        public ValueTask<string> RenderAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent,
            TModel
        >(TModel model, HtmlRenderOptions? options = null, CancellationToken cancellationToken = default)
            where TComponent : IHtmlTemplate<TModel>
        {
            Argument.IsNotNull(renderer);

            var parameters = new Dictionary<string, object?>(1, StringComparer.Ordinal)
            {
                [nameof(IHtmlTemplate<TModel>.Model)] = model,
            };

            return renderer.RenderAsync<TComponent>(parameters, options, cancellationToken);
        }

        /// <summary>Renders a Razor component with named parameters using default render options.</summary>
        /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
        /// <param name="parameters">Component parameters keyed by property name.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>The rendered HTML markup.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> or <paramref name="parameters"/> is <see langword="null"/>.</exception>
        public ValueTask<string> RenderAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
        >(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken = default)
            where TComponent : IComponent
        {
            Argument.IsNotNull(renderer);
            Argument.IsNotNull(parameters);

            return renderer.RenderAsync<TComponent>(parameters, options: null, cancellationToken);
        }

        /// <summary>Renders a Razor component with named parameters and explicit render options.</summary>
        /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
        /// <param name="parameters">Component parameters keyed by property name.</param>
        /// <param name="options">Optional culture and render settings.</param>
        /// <returns>The rendered HTML markup.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> or <paramref name="parameters"/> is <see langword="null"/>.</exception>
        public ValueTask<string> RenderAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
        >(IReadOnlyDictionary<string, object?> parameters, HtmlRenderOptions? options)
            where TComponent : IComponent
        {
            Argument.IsNotNull(renderer);
            Argument.IsNotNull(parameters);

            return renderer.RenderAsync<TComponent>(parameters, options, CancellationToken.None);
        }

        /// <summary>
        /// Renders a parameterless Razor email component to HTML and automatically derives its plain-text fallback via
        /// <see cref="HtmlPlainText.Convert"/>.
        /// </summary>
        /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
        /// <param name="options">Optional culture and render settings.</param>
        /// <param name="plainTextOptions">Optional plain-text conversion settings.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>A <see cref="RenderedEmail"/> containing both HTML and plain-text bodies.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> is <see langword="null"/>.</exception>
        public ValueTask<RenderedEmail> RenderEmailAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
        >(
            HtmlRenderOptions? options = null,
            HtmlPlainTextOptions? plainTextOptions = null,
            CancellationToken cancellationToken = default
        )
            where TComponent : IComponent
        {
            Argument.IsNotNull(renderer);

            return _RenderEmailCoreAsync<TComponent>(
                renderer,
                parameters: null,
                options,
                plainTextOptions,
                cancellationToken
            );
        }

        /// <summary>
        /// Renders a strongly-typed <see cref="IHtmlTemplate{TModel}"/> email component with <paramref name="model"/>
        /// and automatically derives its plain-text fallback via <see cref="HtmlPlainText.Convert"/>.
        /// </summary>
        /// <typeparam name="TComponent">The Razor template component type.</typeparam>
        /// <typeparam name="TModel">The model type expected by <typeparamref name="TComponent"/>.</typeparam>
        /// <param name="model">The model passed to the component's <c>Model</c> parameter.</param>
        /// <param name="options">Optional culture and render settings.</param>
        /// <param name="plainTextOptions">Optional plain-text conversion settings.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>A <see cref="RenderedEmail"/> containing both HTML and plain-text bodies.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> is <see langword="null"/>.</exception>
        public ValueTask<RenderedEmail> RenderEmailAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent,
            TModel
        >(
            TModel model,
            HtmlRenderOptions? options = null,
            HtmlPlainTextOptions? plainTextOptions = null,
            CancellationToken cancellationToken = default
        )
            where TComponent : IHtmlTemplate<TModel>
        {
            Argument.IsNotNull(renderer);

            var parameters = new Dictionary<string, object?>(1, StringComparer.Ordinal)
            {
                [nameof(IHtmlTemplate<TModel>.Model)] = model,
            };

            return _RenderEmailCoreAsync<TComponent>(
                renderer,
                parameters,
                options,
                plainTextOptions,
                cancellationToken
            );
        }

        /// <summary>
        /// Renders a Razor email component with named parameters and automatically derives its plain-text fallback via
        /// <see cref="HtmlPlainText.Convert"/>.
        /// </summary>
        /// <typeparam name="TComponent">The Razor component type to render.</typeparam>
        /// <param name="parameters">Component parameters keyed by property name.</param>
        /// <param name="options">Optional culture and render settings.</param>
        /// <param name="plainTextOptions">Optional plain-text conversion settings.</param>
        /// <param name="cancellationToken">A token to cancel the render.</param>
        /// <returns>A <see cref="RenderedEmail"/> containing both HTML and plain-text bodies.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="renderer"/> or <paramref name="parameters"/> is <see langword="null"/>.</exception>
        public ValueTask<RenderedEmail> RenderEmailAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
        >(
            IReadOnlyDictionary<string, object?> parameters,
            HtmlRenderOptions? options = null,
            HtmlPlainTextOptions? plainTextOptions = null,
            CancellationToken cancellationToken = default
        )
            where TComponent : IComponent
        {
            Argument.IsNotNull(renderer);
            Argument.IsNotNull(parameters);

            return _RenderEmailCoreAsync<TComponent>(
                renderer,
                parameters,
                options,
                plainTextOptions,
                cancellationToken
            );
        }
    }

    private static async ValueTask<RenderedEmail> _RenderEmailCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
    >(
        IHtmlRenderer renderer,
        IReadOnlyDictionary<string, object?>? parameters,
        HtmlRenderOptions? options,
        HtmlPlainTextOptions? plainTextOptions,
        CancellationToken cancellationToken
    )
        where TComponent : IComponent
    {
        var html = await renderer.RenderAsync<TComponent>(parameters, options, cancellationToken).ConfigureAwait(false);

        return new RenderedEmail { Html = html, PlainText = HtmlPlainText.Convert(html, plainTextOptions) };
    }
}
