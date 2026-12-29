// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Messaging.Persistence;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;

namespace Headless.Messaging.Storage.SqlServer;

/// <summary>
/// SQL Server-specific configuration for the raw ADO.NET messaging storage backend. The schema that
/// holds the messaging tables is not here: it belongs to the feature, on
/// <see cref="Headless.Messaging.MessagingStorageOptions"/>.
/// </summary>
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class SqlServerMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for SQL Server messaging storage options
    /// (<c>Headless:Messaging:Storage:SqlServer</c>). Default registrations bind this section; named outboxes bind
    /// <c>Headless:Messaging:Storage:SqlServer:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Storage:SqlServer";

    /// <summary>
    /// Gets or sets the database's connection string that will be used to store database entities.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each durable consumer attempt runs in one database transaction that
    /// completes the inbox row, so writes the handler makes through <c>ConsumeContext.UnitOfWork</c> commit or roll
    /// back with it. Defaults to <see langword="true" />, which declares the <c>Transactional</c> inbox guarantee.
    /// </summary>
    /// <remarks>
    /// When <see langword="false" />, the storage declares the <c>Durable</c> guarantee, durable consumers need
    /// <c>MessagingOptions.MinimumInboxGuarantee = InboxGuarantee.Durable</c> to start, and they run with no unit of
    /// work. When <see langword="true" />, a handler that calls <c>IUnitOfWorkFactory.RunAsync(db, …)</c> or saves a
    /// <c>HeadlessDbContext</c> outside that transaction throws <see cref="InvalidOperationException" />, because the
    /// write would commit apart from the inbox row; the EF Core storage commits both together.
    /// An attempt holds one pooled connection and an open transaction while its handler runs. An additional
    /// outbox (<c>AddOutbox(name).UseSqlServer(...)</c>) ignores this setting.
    /// </remarks>
    public bool EnableTransactionalInbox { get; set; } = true;

    /// <summary>
    /// Gets or sets the width of the lease holder column, in characters: the longest node owner tag a row lease
    /// records. Defaults to <see cref="DataStorageConstants.LeaseHolderMaxLength" /> (512). It must be at least
    /// <see cref="DataStorageConstants.MinimumLeaseHolderMaxLength" /> (405), the longest tag coordination issues, and at
    /// most 850, the widest holder a fenced-row table accepts.
    /// </summary>
    public int LeaseHolderMaxLength { get; set; } = DataStorageConstants.LeaseHolderMaxLength;

    /// <summary>Creates an unopened connection to the configured database.</summary>
    internal SqlConnection CreateConnection() => new(ConnectionString);

    /// <summary>Describes this database to the relational messaging storage.</summary>
    internal RelationalMessagingStorage ToStorage()
    {
        return new RelationalMessagingStorage(
            SqlServerDialect.Instance,
            "SqlServer",
            CreateConnection,
            LeaseHolderMaxLength
        )
        {
            SeekHint = "WITH (FORCESEEK)",
        };
    }
}

internal sealed class SqlServerMessagingOptionsValidator : AbstractValidator<SqlServerMessagingOptions>
{
    public SqlServerMessagingOptionsValidator()
    {
        RuleFor(x => x)
            .Must(x => !string.IsNullOrWhiteSpace(x.ConnectionString))
            .WithMessage(
                "SQL Server messaging storage requires a ConnectionString. "
                    + "Configure via UseSqlServer(connectionString) or UseSqlServer(options => options.ConnectionString = ...)"
            );

        RuleFor(x => x.LeaseHolderMaxLength)
            .InclusiveBetween(
                DataStorageConstants.MinimumLeaseHolderMaxLength,
                DataStorageConstants.MaximumLeaseHolderMaxLength
            );
    }
}
