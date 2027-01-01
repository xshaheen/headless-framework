// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.MultiTenancy;
using Headless.Primitives;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging;

/// <summary>
/// Sets <see cref="ICurrentTenant"/> to the resolved consume tenant for the inner handler. A message without a tenant
/// runs with no tenant, never with one the consumer loop happens to carry.
/// </summary>
public sealed class TenantPropagationConsumeMiddleware(
    ICurrentTenant currentTenant,
    ILogger<TenantPropagationConsumeMiddleware>? logger = null
) : IConsumeMiddleware<ConsumeContext>
{
    /// <summary>Framework priority for tenant restoration middleware.</summary>
    public const int Priority = -1000;

    private readonly ICurrentTenant _currentTenant = Argument.IsNotNull(currentTenant);

    /// <inheritdoc/>
    public async ValueTask<Result> InvokeAsync(
        ConsumeContext context,
        ConsumeNext next,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(next);

        if (context.TenantId is { } tenantId)
        {
            logger?.TenantContextSwitched(tenantId);
        }

        using var scope = _currentTenant.Change(context.TenantId);

        return await next(cancellationToken).ConfigureAwait(false);
    }
}
