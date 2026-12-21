// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Components;

namespace Headless.HtmlRendering;

/// <summary>
/// Marks a Razor component that accepts a single strongly-typed <typeparamref name="TModel"/> parameter so callers
/// can invoke <see cref="HtmlRendererExtensions.RenderAsync{TComponent, TModel}"/> with compile-time checking.
/// </summary>
/// <typeparam name="TModel">The model type required by the template component.</typeparam>
[PublicAPI]
public interface IHtmlTemplate<TModel> : IComponent
{
    /// <summary>Gets or sets the strongly-typed model rendered by the template.</summary>
    TModel Model { get; set; }
}

/// <summary>
/// Base class for Razor document and email components that read culture, text direction, and cancellation from the
/// active <see cref="HtmlRenderContext"/>.
/// </summary>
/// <remarks>
/// Derive from this class (or from <see cref="HtmlTemplateBase{TModel}"/>) in <c>.razor</c> templates via
/// <c>@inherits</c>. When rendered outside <see cref="IHtmlRenderer"/>, culture properties fall back to the ambient
/// <see cref="CultureInfo.CurrentCulture"/> and <see cref="CultureInfo.CurrentUICulture"/>.
/// </remarks>
[PublicAPI]
public abstract class HtmlComponentBase : ComponentBase
{
    /// <summary>Gets or sets the cascaded render context supplied by <see cref="IHtmlRenderer"/>.</summary>
    [CascadingParameter]
    protected HtmlRenderContext? RenderContext { get; set; }

    /// <summary>Gets the active formatting culture for numbers, dates, and currencies.</summary>
    protected CultureInfo Culture => RenderContext?.Culture ?? CultureInfo.CurrentCulture;

    /// <summary>Gets the active UI culture for localized text, <c>lang</c>, and text direction.</summary>
    protected CultureInfo UiCulture => RenderContext?.UiCulture ?? CultureInfo.CurrentUICulture;

    /// <summary>Gets the BCP-47 language tag for the HTML <c>lang</c> attribute (for example <c>ar-EG</c> or <c>en-US</c>).</summary>
    protected string Language => RenderContext?.Language ?? UiCulture.Name;

    /// <summary>Gets whether the active UI culture writes right-to-left.</summary>
    protected bool IsRightToLeft => RenderContext?.IsRightToLeft ?? UiCulture.TextInfo.IsRightToLeft;

    /// <summary>Gets the HTML <c>dir</c> attribute value (<c>"rtl"</c> or <c>"ltr"</c>).</summary>
    protected string Direction => IsRightToLeft ? "rtl" : "ltr";

    /// <summary>Gets the cancellation token passed to the render call, or <see cref="CancellationToken.None"/>.</summary>
    protected CancellationToken RenderCancellationToken => RenderContext?.CancellationToken ?? CancellationToken.None;
}

/// <summary>
/// Base class for strongly-typed Razor HTML templates that accept a single <typeparamref name="TModel"/> parameter.
/// </summary>
/// <remarks>
/// Derive from this class in <c>.razor</c> files using <c>@inherits HtmlTemplateBase&lt;MyModel&gt;</c> and render
/// the component with <see cref="HtmlRendererExtensions.RenderAsync{TComponent, TModel}"/>.
/// </remarks>
/// <typeparam name="TModel">The model type passed to the template.</typeparam>
[PublicAPI]
public abstract class HtmlTemplateBase<TModel> : HtmlComponentBase, IHtmlTemplate<TModel>
{
    /// <inheritdoc />
    [Parameter]
    [EditorRequired]
    public TModel Model { get; set; } = default!;
}
