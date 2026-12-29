// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Headless.Sql.Sqlite;

/// <summary>
/// <see cref="IConnectionStringChecker"/> implementation for SQLite that probes whether a
/// database file exists and can be opened without creating a missing file.
/// </summary>
/// <remarks>
/// Unlike the server-based checkers, SQLite does not have a separate server-reachability step.
/// File-backed connection strings that use the default <c>ReadWriteCreate</c> mode are opened
/// with <see cref="SqliteOpenMode.ReadWrite"/> so probing a missing file reports
/// <c>DatabaseExists: false</c> without creating an empty database file on disk. In-memory
/// databases (<c>:memory:</c>, <c>Mode=Memory</c>) are opened as configured. Any error is caught,
/// logged as a warning, and surfaced through the returned tuple rather than re-thrown.
/// </remarks>
/// <param name="logger">Logger used to record connection errors at warning level.</param>
public sealed class SqliteConnectionStringChecker(ILogger<SqliteConnectionStringChecker> logger)
    : IConnectionStringChecker
{
    /// <inheritdoc />
    public async Task<ConnectionCheckResult> CheckAsync(
        string connectionString,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            _ApplyNoCreateProbeMode(builder);

            await using var connection = new SqliteConnection(builder.ConnectionString);

            await SqlCancellation
                .ObserveAsync(connection.OpenAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);

            return new ConnectionCheckResult(Connected: true, DatabaseExists: true);
        }
        catch (Exception e) when (SqlCancellation.IsCancellation(e, cancellationToken))
        {
            throw SqlCancellation.ToOperationCanceled(e, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogErrorCheckingConnectionString(e);

            return new ConnectionCheckResult(Connected: false, DatabaseExists: false);
        }
    }

    private static void _ApplyNoCreateProbeMode(SqliteConnectionStringBuilder builder)
    {
        if (
            builder.Mode != SqliteOpenMode.ReadWriteCreate
            || string.Equals(builder.DataSource, ":memory:", StringComparison.Ordinal)
        )
        {
            return;
        }

        var dataSource = builder.DataSource;

        if (!dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            builder.Mode = SqliteOpenMode.ReadWrite;
            return;
        }

        var fragmentIndex = dataSource.IndexOf('#', StringComparison.Ordinal);
        var beforeFragment = fragmentIndex >= 0 ? dataSource[..fragmentIndex] : dataSource;
        var fragment = fragmentIndex >= 0 ? dataSource[fragmentIndex..] : string.Empty;
        var queryIndex = beforeFragment.IndexOf('?', StringComparison.Ordinal);
        var pathPart = queryIndex >= 0 ? beforeFragment[5..queryIndex] : beforeFragment[5..];

        if (string.Equals(pathPart, ":memory:", StringComparison.Ordinal))
        {
            return;
        }

        if (queryIndex < 0)
        {
            builder.Mode = SqliteOpenMode.ReadWrite;
            return;
        }

        var query = beforeFragment[(queryIndex + 1)..];
        var parts = query.Split('&');
        var rewritten = false;

        for (var i = 0; i < parts.Length; i++)
        {
            if (string.Equals(parts[i], "mode=memory", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(parts[i], "mode=rwc", StringComparison.OrdinalIgnoreCase))
            {
                // SQLite rejects URI mode=rwc unless SQLITE_OPEN_CREATE is set, so downgrade both to rw.
                parts[i] = "mode=rw";
                rewritten = true;
            }
        }

        if (rewritten)
        {
            builder.DataSource = string.Concat(beforeFragment[..(queryIndex + 1)], string.Join('&', parts), fragment);
        }

        builder.Mode = SqliteOpenMode.ReadWrite;
    }
}

internal static partial class SqliteConnectionStringCheckerLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "ErrorCheckingConnectionString",
        Level = LogLevel.Warning,
        Message = "Error while checking connection string"
    )]
    internal static partial void LogErrorCheckingConnectionString(this ILogger logger, Exception exception);
}
