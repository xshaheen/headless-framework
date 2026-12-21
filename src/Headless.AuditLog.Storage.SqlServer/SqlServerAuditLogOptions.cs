// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.AuditLog.SqlServer;

/// <summary>Connection and command options for the SQL Server audit-log storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerAuditLogOptions : RelationalAuditLogOptions
{
    /// <summary>The canonical configuration section path for SQL Server audit-log storage options (<c>Headless:AuditLog:Storage:SqlServer</c>).</summary>
    public const string SectionPath = "Headless:AuditLog:Storage:SqlServer";
}

internal sealed class SqlServerAuditLogOptionsValidator : RelationalAuditLogOptionsValidator<SqlServerAuditLogOptions>;
