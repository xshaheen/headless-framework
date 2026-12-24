// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.AuditLog.PostgreSql;

/// <summary>Connection and command options for the PostgreSql audit-log storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class PostgreSqlAuditLogOptions : RelationalAuditLogOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL audit-log storage options (<c>Headless:AuditLog:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:AuditLog:Storage:PostgreSql";
}

internal sealed class PostgreSqlAuditLogOptionsValidator
    : RelationalAuditLogOptionsValidator<PostgreSqlAuditLogOptions>;
