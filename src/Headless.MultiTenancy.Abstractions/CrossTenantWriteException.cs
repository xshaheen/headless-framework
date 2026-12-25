// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.MultiTenancy;

/// <summary>
/// Thrown when a tenant write guard finds a tenant-owned write that does not match the current tenant. Answers HTTP 409
/// with <c>g:cross_tenant_write</c>.
/// </summary>
/// <remarks>
/// Never retry it. Exclude it from a catch-all retry policy such as <c>Policy.Handle&lt;Exception&gt;()</c>: a retry
/// fails the same way or, when the current tenant changes between attempts, saves the unsafe write.
/// </remarks>
/// <param name="entityType">The CLR entity type name that failed the guard.</param>
/// <param name="operation">The operation that failed the guard, for example <c>Added</c>, <c>Modified</c>, or <c>Deleted</c>.</param>
/// <param name="innerException">The exception that caused this one, if any.</param>
[PublicAPI]
public sealed class CrossTenantWriteException(string entityType, string operation, Exception? innerException = null)
    : ConflictException(
        Error.Conflict(TenancyErrors.CrossTenantWrite()),
        $"Tenant-owned {operation} write for entity type '{entityType}' does not match the current tenant context.",
        innerException
    )
{
    /// <summary>Stable failure category name used in structured diagnostics and logs.</summary>
    public const string FailureCategoryName = "CrossTenantWrite";

    /// <summary>Gets the CLR entity type name that failed the guard.</summary>
    public string EntityType { get; } = entityType;

    /// <summary>Gets the operation that failed the guard.</summary>
    public string Operation { get; } = operation;
}
