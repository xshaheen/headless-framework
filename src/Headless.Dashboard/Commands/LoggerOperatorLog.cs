// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Microsoft.Extensions.Logging;

namespace Headless.Dashboard;

/// <summary>
/// The default operator-log sink: writes each entry as one structured <c>ILogger</c> event under the
/// <c>Headless.Dashboard.OperatorLog</c> category, so the host's log pipeline keeps the audit trail without any storage
/// of the dashboard's own.
/// </summary>
internal sealed class LoggerOperatorLog(ILoggerFactory loggerFactory) : IDashboardOperatorLog
{
    /// <summary>The log category every entry is written under, so a host can route the audit trail on its own.</summary>
    public const string Category = "Headless.Dashboard.OperatorLog";

    /// <summary>
    /// The most row ids included in one structured log event; custom <see cref="IDashboardOperatorLog"/> sinks still
    /// receive the full <see cref="OperatorLogEntry.Ids"/> list.
    /// </summary>
    internal const int MaxLoggedIds = 20;

    private readonly ILogger _logger = loggerFactory.CreateLogger(Category);

    public ValueTask WriteAsync(OperatorLogEntry entry, CancellationToken cancellationToken)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return ValueTask.CompletedTask;
        }

        var ids = entry.Ids.Count <= MaxLoggedIds ? entry.Ids : [.. entry.Ids.Take(MaxLoggedIds)];
        var reason = _EscapeControlCharacters(entry.Reason);
        var cursor = _EscapeControlCharacters(entry.Cursor);

        _logger.OperatorAction(
            entry.Actor,
            entry.Channel,
            entry.Action,
            entry.CommandId,
            entry.Module,
            entry.Count,
            entry.Done,
            entry.Skipped,
            entry.Failed,
            reason,
            entry.OperationId,
            ids,
            entry.Ids.Count,
            entry.Scope,
            cursor
        );

        return ValueTask.CompletedTask;
    }

    private static string? _EscapeControlCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var firstEscape = -1;

        for (var i = 0; i < value.Length; i++)
        {
            if (_NeedsEscape(value[i]))
            {
                firstEscape = i;
                break;
            }
        }

        if (firstEscape < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 8);
        builder.Append(value, 0, firstEscape);

        for (var i = firstEscape; i < value.Length; i++)
        {
            var c = value[i];

            switch (c)
            {
                case '\r':
                    builder.Append(@"\r");
                    break;
                case '\n':
                    builder.Append(@"\n");
                    break;
                case '\t':
                    builder.Append(@"\t");
                    break;
                default:
                    if (_NeedsEscape(c))
                    {
                        builder.Append(@"\u");
                        builder.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private static bool _NeedsEscape(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';
}

internal static partial class LoggerOperatorLogMessages
{
    [LoggerMessage(
        EventId = 2220,
        EventName = "DashboardOperatorAction",
        Level = LogLevel.Information,
        Message = "Dashboard operator {Actor} ({Channel}) {Action} {CommandId} in module {ModuleId}: {Count} rows, "
            + "{Done} done, {Skipped} skipped, {Failed} failed; reason: {Reason}; operation {OperationId}; "
            + "ids {Ids} ({IdCount} total); scope {Scope}; cursor {Cursor}"
    )]
    internal static partial void OperatorAction(
        this ILogger logger,
        string actor,
        DashboardChannels channel,
        OperatorLogAction action,
        string commandId,
        string moduleId,
        long count,
        long done,
        long skipped,
        long failed,
        string? reason,
        string? operationId,
        IReadOnlyList<string> ids,
        int idCount,
        string? scope,
        string? cursor
    );
}
