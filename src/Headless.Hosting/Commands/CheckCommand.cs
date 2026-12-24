// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>The <c>check</c> verb of <c>RunHeadlessAsync</c>: runs the host's health checks once and prints one line per check.</summary>
internal sealed class CheckCommand : IHostCommand
{
    public static HostCommandSyntax Syntax { get; } = new("check", "Usage: check");

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        var services = context.Services;
        var registrations = services.GetService<IOptions<HealthCheckServiceOptions>>()?.Value.Registrations ?? [];
        IReadOnlyList<string> skipped =
        [
            .. registrations
                .Where(static x => x.Tags.Contains(HeadlessHealthCheckTags.HostState))
                .Select(static x => x.Name)
                .Order(StringComparer.Ordinal),
        ];

        // Absent when nothing called AddHealthChecks, so there is nothing to run.
        var healthChecks = services.GetService<HealthCheckService>();
        var report = healthChecks is null
            ? null
            : await healthChecks
                .CheckHealthAsync(static x => !x.Tags.Contains(HeadlessHealthCheckTags.HostState), cancellationToken)
                .ConfigureAwait(false);

        var rows = new List<HostCommandRow>();

        if (report is not null)
        {
            foreach (var (name, entry) in report.Entries.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                rows.Add(
                    new([name, _Status(entry.Status), HostCommandTable.Duration(entry.Duration)], _Description(entry))
                );
            }
        }

        foreach (var name in skipped)
        {
            rows.Add(new([name, "Skipped", "-"], "Reports the state of a running host; not run before start."));
        }

        if (rows.Count == 0)
        {
            await context
                .WriteErrorAsync("No health checks are registered.\n", cancellationToken)
                .ConfigureAwait(false);
        }

        await context
            .WriteOutputAsync(HostCommandTable.Format(rows, rightAlignedColumn: 2), cancellationToken)
            .ConfigureAwait(false);

        return report?.Entries.Values.Any(static x => x.Status == HealthStatus.Unhealthy) == true
            ? HostCommandExitCodes.Failure
            : HostCommandExitCodes.Success;
    }

    private static string _Status(HealthStatus status) =>
        status switch
        {
            HealthStatus.Unhealthy => "Unhealthy",
            HealthStatus.Degraded => "Degraded",
            HealthStatus.Healthy => "Healthy",
            _ => ((int)status).ToString(CultureInfo.InvariantCulture),
        };

    private static string _Description(HealthReportEntry entry)
    {
        // Health endpoints keep the driver's message out of the description because they are often anonymous. This
        // command runs in the operator's own terminal or deploy log, where that message is what explains the failure.
        var description = entry.Description ?? "";
        var error = entry.Exception?.GetBaseException().Message;

        if (string.IsNullOrWhiteSpace(error) || string.Equals(error, description, StringComparison.Ordinal))
        {
            return description;
        }

        return string.IsNullOrWhiteSpace(description) ? error : $"{description} {error}";
    }
}
