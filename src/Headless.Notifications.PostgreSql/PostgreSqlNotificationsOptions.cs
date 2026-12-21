// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Notifications.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL notification ledger provider.</summary>
[PublicAPI]
public sealed class PostgreSqlNotificationsOptions : RelationalNotificationsOptions;

internal sealed class PostgreSqlNotificationsOptionsValidator
    : RelationalNotificationsOptionsValidator<PostgreSqlNotificationsOptions>;

internal sealed class PostgreSqlNotificationsStorageOptionsValidator : AbstractValidator<NotificationsStorageOptions>
{
    public PostgreSqlNotificationsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
