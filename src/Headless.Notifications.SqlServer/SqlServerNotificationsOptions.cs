// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Notifications.SqlServer;

/// <summary>Connection and command options for the SQL Server notification ledger provider.</summary>
[PublicAPI]
public sealed class SqlServerNotificationsOptions : RelationalNotificationsOptions;

internal sealed class SqlServerNotificationsOptionsValidator
    : RelationalNotificationsOptionsValidator<SqlServerNotificationsOptions>;

internal sealed class SqlServerNotificationsStorageOptionsValidator : AbstractValidator<NotificationsStorageOptions>
{
    public SqlServerNotificationsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
    }
}
