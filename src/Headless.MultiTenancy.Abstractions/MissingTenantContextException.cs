// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.MultiTenancy;

/// <summary>
/// Thrown when an operation needs a tenant and none is set, neither through <see cref="ICurrentTenant.Change"/> nor in
/// the operation's own options. Answers HTTP 403 with <c>g:tenant_required</c>.
/// </summary>
/// <remarks>Every Headless component that needs a tenant throws this type. A retry fails the same way.</remarks>
/// <param name="message">
/// The text for the logs, or <see langword="null"/> for one that explains how to set the tenant.
/// </param>
/// <param name="innerException">The exception that caused this one, if any.</param>
[PublicAPI]
public sealed class MissingTenantContextException(string? message = null, Exception? innerException = null)
    : ForbiddenException(Error.Forbidden(TenancyErrors.TenantRequired()), message ?? _DefaultMessage, innerException)
{
    private const string _DefaultMessage =
        "An operation required an ambient tenant context but none was set. "
        + "Wrap the call in ICurrentTenant.Change(tenantId) to scope the AsyncLocal "
        + "accessor, or pass the tenant identifier explicitly through the operation's options.";
}
