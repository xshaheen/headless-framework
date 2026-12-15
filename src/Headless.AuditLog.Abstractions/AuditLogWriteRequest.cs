// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.AuditLog;

/// <summary>Describes an explicit audit event to record.</summary>
[PublicAPI]
public sealed class AuditLogWriteRequest
{
    /// <summary>Gets the dot-namespaced action name.</summary>
    /// <exception cref="ArgumentException">The initialized value is empty or consists only of white-space characters.</exception>
    public required string Action
    {
        get;
        init => field = Argument.IsNotNullOrWhiteSpace(value);
    }

    /// <summary>The event instant, stored in UTC. When omitted, the writer uses the registered <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Gets the optional CLR type name of the related entity.</summary>
    public string? EntityType { get; init; }

    /// <summary>Gets the optional string representation of the related entity's primary key.</summary>
    public string? EntityId { get; init; }

    /// <summary>Payload stored in the entry's new values after applying <see cref="AuditLogOptions.SensitiveDataKeys"/>.</summary>
    public Dictionary<string, object?>? Data { get; init; }

    /// <summary>
    /// Metadata for Entity Framework entry enrichers. The writer never stores it in <see cref="Data"/>.
    /// Raw PostgreSQL and SQL Server storage ignore it.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Properties { get; init; }

    /// <summary>Gets whether the audited operation succeeded. The default is <see langword="true"/>.</summary>
    public bool Success { get; init; } = true;

    /// <summary>Gets the optional error code for an unsuccessful operation.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Gets the client IP address to record. <see langword="null"/> records the one
    /// <see cref="IAuditClientInfoProvider"/> reports for the current request, if any. Longer values are truncated to
    /// the column limit.
    /// </summary>
    public string? IpAddress { get; init; }

    /// <summary>
    /// Gets the client <c>User-Agent</c> to record. <see langword="null"/> records the one
    /// <see cref="IAuditClientInfoProvider"/> reports for the current request, if any. Longer values are truncated to
    /// the column limit.
    /// </summary>
    public string? UserAgent { get; init; }

    /// <inheritdoc/>
    public override string ToString()
    {
        return nameof(AuditLogWriteRequest);
    }
}
