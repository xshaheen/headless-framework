// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Headless.HtmlRendering.Razor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Singleton <see cref="IHtmlRenderer"/> backed by ASP.NET Core's <see cref="HtmlRenderer"/>. Creates and disposes a
/// fresh <see cref="AsyncServiceScope"/> and <see cref="HtmlRenderer"/> per render call so concurrent renders stay
/// isolated and rendered component trees are released immediately.
/// </summary>
internal sealed class RazorHtmlRenderer(
    IServiceScopeFactory scopeFactory,
    IOptions<RazorHtmlRenderingOptions> razorOptions,
    ILoggerFactory? loggerFactory = null
) : IHtmlRenderer
{
    private static readonly HtmlEncoder _DefaultHtmlEncoder = HtmlEncoder.Create(UnicodeRanges.All);

    public async ValueTask<string> RenderAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent
    >(IReadOnlyDictionary<string, object?>? parameters, HtmlRenderOptions? options, CancellationToken cancellationToken)
        where TComponent : IComponent
    {
        cancellationToken.ThrowIfCancellationRequested();

        var configuredOptions = razorOptions.Value;
        var (culture, uiCulture) = _ResolveCultures(options, configuredOptions);
        var context = new HtmlRenderContext
        {
            Culture = culture,
            UiCulture = uiCulture,
            CancellationToken = cancellationToken,
        };

        await using var scope = scopeFactory.CreateAsyncScope();
        var encoder = configuredOptions.HtmlEncoder ?? _DefaultHtmlEncoder;
        var serviceProvider = new HtmlEncoderServiceProvider(scope.ServiceProvider, encoder);
        await using var renderer = new HtmlRenderer(serviceProvider, loggerFactory ?? NullLoggerFactory.Instance);

        return await renderer
            .Dispatcher.InvokeAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var cultureScope = CultureHelper.Use(culture, uiCulture);
                var hostParameters = HtmlRenderContextHost.CreateParameters(typeof(TComponent), parameters, context);
                // Stay on HtmlRenderer's SynchronizationContext so root.ToHtmlString() satisfies Dispatcher.AssertAccess().
                var root = await renderer
                    .RenderComponentAsync<HtmlRenderContextHost>(hostParameters)
                    .ConfigureAwait(true);

                cancellationToken.ThrowIfCancellationRequested();

                return root.ToHtmlString();
            })
            .ConfigureAwait(false);
    }

    private static (CultureInfo Culture, CultureInfo UiCulture) _ResolveCultures(
        HtmlRenderOptions? renderOptions,
        RazorHtmlRenderingOptions configuredOptions
    )
    {
        if (renderOptions?.Culture is not null)
        {
            return (renderOptions.Culture, renderOptions.UiCulture ?? renderOptions.Culture);
        }

        if (renderOptions?.UiCulture is not null)
        {
            var formattingCulture = string.IsNullOrWhiteSpace(configuredOptions.DefaultCulture)
                ? CultureInfo.CurrentCulture
                : CultureInfo.GetCultureInfo(configuredOptions.DefaultCulture);

            return (formattingCulture, renderOptions.UiCulture);
        }

        if (!string.IsNullOrWhiteSpace(configuredOptions.DefaultCulture))
        {
            var fallback = CultureInfo.GetCultureInfo(configuredOptions.DefaultCulture);

            return (fallback, fallback);
        }

        return (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
    }
}
