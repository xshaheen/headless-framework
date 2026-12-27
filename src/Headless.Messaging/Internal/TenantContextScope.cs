// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

internal static class TenantContextScope
{
    public static string? ResolveTenantId(IDictionary<string, string?> headers, ILogger? logger)
    {
        if (!headers.TryGetValue(Headers.TenantId, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.Length > MessageOptions.TenantIdMaxLength || Headers.HasControlCharacter(value))
        {
            logger?.TenantIdHeaderRejected(value.Length);
            return null;
        }

        return value;
    }

    /// <summary>
    /// Runs the caller's scope under the envelope's tenant, or under no tenant when the envelope names none, so work for
    /// a tenantless message never picks up a tenant the caller runs under.
    /// </summary>
    public static IDisposable? ChangeFromEnvelope(IServiceProvider serviceProvider, Message message, ILogger? logger)
    {
        var currentTenant = serviceProvider.GetService<ICurrentTenant>();
        if (currentTenant is null)
        {
            return null;
        }

        var tenantId = ResolveTenantId(message.Headers, logger);
        if (tenantId is not null)
        {
            logger?.TenantContextSwitched(tenantId);
        }

        return currentTenant.Change(tenantId);
    }
}
