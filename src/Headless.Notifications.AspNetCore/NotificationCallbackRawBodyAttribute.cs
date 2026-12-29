// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications;
using Headless.Notifications.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Microsoft.AspNetCore.Mvc;

/// <summary>
/// Disables MVC's form value providers and enables bounded request-body buffering on a delivery-status webhook action
/// so <see cref="NotificationCallbackMvcExtensions"/> receives the exact raw request bytes under
/// <see cref="MaxBodyBytes"/> enforcement even when the provider sends <c>application/x-www-form-urlencoded</c> or
/// <c>multipart/form-data</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class NotificationCallbackRawBodyAttribute : Attribute, IResourceFilter
{
    /// <summary>
    /// Gets or sets the maximum buffered request body size in bytes. Defaults to
    /// <see cref="NotificationCallbackEndpointOptions.DefaultMaxBodyBytes"/> (256 KiB).
    /// </summary>
    public int MaxBodyBytes { get; init; } = NotificationCallbackEndpointOptions.DefaultMaxBodyBytes;

    /// <inheritdoc />
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        Argument.IsNotNull(context);
        Argument.IsPositive(MaxBodyBytes);

        var factories = context.ValueProviderFactories;

        for (var i = factories.Count - 1; i >= 0; i--)
        {
            if (
                factories[i]
                is FormValueProviderFactory
                    or FormFileValueProviderFactory
                    or JQueryFormValueProviderFactory
            )
            {
                factories.RemoveAt(i);
            }
        }

        var effectiveMaxBodyBytes =
            context.HttpContext.Items.TryGetValue(
                NotificationCallbackHttpExecutor.RawBodyMaxBytesItemKey,
                out var existingMaxObj
            ) && existingMaxObj is int existingMaxBytes
                ? Math.Min(existingMaxBytes, MaxBodyBytes)
                : MaxBodyBytes;

        // Reserve one byte past effectiveMaxBodyBytes so the executor can detect an oversized chunked body and
        // return 413 instead of FileBufferingReadStream throwing IOException("Buffer limit exceeded.") on overflow.
        context.HttpContext.Items[NotificationCallbackHttpExecutor.RawBodyMaxBytesItemKey] = effectiveMaxBodyBytes;
        context.HttpContext.Request.EnableBuffering(
            bufferThreshold: Math.Min(32 * 1024, effectiveMaxBodyBytes),
            bufferLimit: (long)effectiveMaxBodyBytes + 1
        );
    }

    /// <inheritdoc />
    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
