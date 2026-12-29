// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Npgsql;

namespace Headless.Search.PostgreSql;

/// <summary>Connection and schema options for the PostgreSQL search provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlSearchOptions
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL search options (<c>Headless:Search:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:Search:PostgreSql";

    /// <summary>
    /// Gets or sets the connection string of the database that receives the search functions. Required unless
    /// <see cref="DataSource"/> is set; the parameterless <c>UsePostgreSql()</c> takes the connection registered by
    /// <c>AddPostgreSqlSql</c>.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="ConnectionString"/> when set. Use this to share a data source with connection pooling already
    /// configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    /// <summary>
    /// Gets or sets the schema that holds the search functions. The default is
    /// <see cref="HeadlessStorageDefaults.Schema" /> (<c>headless</c>). EF Core models that map the function must name
    /// the same schema.
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;

    internal NpgsqlConnection CreateConnection() =>
        DataSource is not null ? DataSource.CreateConnection() : new NpgsqlConnection(ConnectionString);
}

internal sealed class PostgreSqlSearchOptionsValidator : AbstractValidator<PostgreSqlSearchOptions>
{
    public PostgreSqlSearchOptionsValidator()
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage("A PostgreSQL connection string is required.")
            .When(static x => x.DataSource is null);
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
