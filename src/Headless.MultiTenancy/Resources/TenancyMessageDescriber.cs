// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.MultiTenancy.Resources;

/// <summary>
/// Factory methods that create <see cref="ErrorDescriptor"/> instances for tenant-catalog resolution
/// failures. Codes follow the <c>g:snake_case</c> shape.
/// </summary>
[PublicAPI]
public static class TenancyMessageDescriber
{
    /// <summary>
    /// Returns the secure-by-default descriptor shared by unknown, disabled, and claim-mismatch
    /// outcomes (<c>g:tenant_resolution_failed</c>).
    /// </summary>
    public static ErrorDescriptor ResolutionFailed()
    {
        return new(code: TenancyErrorCodes.ResolutionFailed, description: Messages.g_tenant_resolution_failed);
    }

    /// <summary>
    /// Returns a descriptor indicating the identifier has no matching catalog row (<c>g:tenant_unknown</c>).
    /// Surfaced only when diagnostics are enabled.
    /// </summary>
    public static ErrorDescriptor Unknown()
    {
        return new(code: TenancyErrorCodes.Unknown, description: Messages.g_tenant_unknown);
    }

    /// <summary>
    /// Returns a descriptor indicating the identifier resolved to a disabled tenant (<c>g:tenant_disabled</c>).
    /// Surfaced only when diagnostics are enabled.
    /// </summary>
    public static ErrorDescriptor Disabled()
    {
        return new(code: TenancyErrorCodes.Disabled, description: Messages.g_tenant_disabled);
    }

    /// <summary>
    /// Returns a descriptor indicating the identifier-resolved tenant does not match the authenticated
    /// tenant claim (<c>g:tenant_identifier_mismatch</c>). Surfaced only when diagnostics are enabled.
    /// </summary>
    public static ErrorDescriptor IdentifierMismatch()
    {
        return new(code: TenancyErrorCodes.IdentifierMismatch, description: Messages.g_tenant_identifier_mismatch);
    }

    /// <summary>
    /// Returns a descriptor indicating the identifier failed shape validation before any cache or
    /// store lookup (<c>g:tenant_identifier_invalid</c>).
    /// </summary>
    public static ErrorDescriptor IdentifierInvalid()
    {
        return new(code: TenancyErrorCodes.IdentifierInvalid, description: Messages.g_tenant_identifier_invalid);
    }

    /// <summary>
    /// Returns a descriptor for an operation that required an ambient tenant context when none was set
    /// (<c>g:tenant_required</c>).
    /// </summary>
    public static ErrorDescriptor TenantRequired()
    {
        return new(code: TenancyErrorCodes.TenantRequired, description: Messages.g_tenant_required);
    }

    /// <summary>
    /// Returns a descriptor for a tenant-owned write that does not match the current tenant context
    /// (<c>g:cross_tenant_write</c>).
    /// </summary>
    public static ErrorDescriptor CrossTenantWrite()
    {
        return new(code: TenancyErrorCodes.CrossTenantWrite, description: Messages.g_cross_tenant_write);
    }

    /// <summary>
    /// Returns a descriptor for an operation that named a tenant other than the current tenant context
    /// (<c>g:tenant_mismatch</c>).
    /// </summary>
    public static ErrorDescriptor TenantMismatch()
    {
        return new(code: TenancyErrorCodes.TenantMismatch, description: Messages.g_tenant_mismatch);
    }
}
