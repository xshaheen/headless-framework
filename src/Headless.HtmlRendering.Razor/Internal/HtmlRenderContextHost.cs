// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Internal root host component that cascades an immutable <see cref="HtmlRenderContext"/> around the target
/// component without emitting any wrapper HTML element.
/// </summary>
internal sealed class HtmlRenderContextHost : ComponentBase
{
    [Parameter]
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
    public required Type ComponentType { get; set; }

    [Parameter]
    public IReadOnlyDictionary<string, object?>? ComponentParameters { get; set; }

    [Parameter]
    public required HtmlRenderContext Context { get; set; }

    public static ParameterView CreateParameters(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType,
        IReadOnlyDictionary<string, object?>? componentParameters,
        HtmlRenderContext context
    )
    {
        return ParameterView.FromDictionary(
            new Dictionary<string, object?>(3, StringComparer.Ordinal)
            {
                [nameof(ComponentType)] = componentType,
                [nameof(ComponentParameters)] = componentParameters,
                [nameof(Context)] = context,
            }
        );
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<CascadingValue<HtmlRenderContext>>(0);
        builder.AddComponentParameter(1, nameof(CascadingValue<HtmlRenderContext>.Value), Context);
        builder.AddComponentParameter(2, nameof(CascadingValue<HtmlRenderContext>.IsFixed), value: true);
        builder.AddComponentParameter(
            3,
            nameof(CascadingValue<HtmlRenderContext>.ChildContent),
            (RenderFragment)_RenderTargetComponent
        );
        builder.CloseComponent();
    }

    private void _RenderTargetComponent(RenderTreeBuilder builder)
    {
        builder.OpenComponent(0, ComponentType);

        if (ComponentParameters is not null)
        {
            var sequence = 1;

            foreach (var (name, value) in ComponentParameters)
            {
                builder.AddComponentParameter(sequence++, name, value);
            }
        }

        builder.CloseComponent();
    }
}
