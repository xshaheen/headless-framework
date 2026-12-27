// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// The <c>retention</c> verb of <c>RunHeadlessAsync</c>: lists registered retention targets or runs bounded retention
/// passes over all enabled targets or named targets.
/// </summary>
internal sealed class RetentionCommand : IHostCommand
{
    private static readonly TimeSpan _DefaultTimeout = TimeSpan.FromMinutes(5);

    public static HostCommandSyntax Syntax { get; } =
        new("retention", "Usage: retention <run|list> [-t|--target <name>]... [--timeout <seconds>]")
        {
            Subcommands = ["run", "list"],
            RequiresSubcommand = true,
            Options =
            [
                new("target", "-t", "--target") { AllowsRepeat = true },
                new(HostCommandOption.TimeoutName, "--timeout")
                {
                    Subcommands = ["run"],
                    Accepts = static value => HostCommandOption.TryParseSeconds(value, out _),
                    ValueDescription = HostCommandOption.Timeout.ValueDescription,
                },
            ],
        };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;
        var requestedTargets = arguments.ValuesOf("target");
        var runner = context.Services.GetService<IRetentionRunner>();

        if (runner is null)
        {
            if (requestedTargets.Count > 0)
            {
                await context
                    .WriteErrorAsync(
                        $"No retention target is named {string.Join(", ", requestedTargets)}.\n",
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return HostCommandExitCodes.Usage;
            }

            await context
                .WriteErrorAsync("No retention targets are registered.\n", cancellationToken)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        var registered = await runner.ListTargetsAsync(cancellationToken).ConfigureAwait(false);

        if (registered.Count == 0)
        {
            if (requestedTargets.Count > 0)
            {
                await context
                    .WriteErrorAsync(
                        $"No retention target is named {string.Join(", ", requestedTargets)}.\n",
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return HostCommandExitCodes.Usage;
            }

            await context
                .WriteErrorAsync("No retention targets are registered.\n", cancellationToken)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        var unknown = requestedTargets
            .Where(name => !registered.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (unknown.Count > 0)
        {
            await context
                .WriteErrorAsync($"No retention target is named {string.Join(", ", unknown)}.\n", cancellationToken)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        if (string.Equals(arguments.Subcommand, "list", StringComparison.Ordinal))
        {
            var listed = registered.Where(t =>
                requestedTargets.Count == 0 || requestedTargets.Contains(t.Name, StringComparer.OrdinalIgnoreCase)
            );

            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([
                        .. listed.Select(static t => new HostCommandRow([
                            t.Name,
                            t.IsEnabled ? "Enabled" : "Disabled",
                        ])),
                    ]),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        var timeout = arguments.Timeout ?? _DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        IReadOnlyList<RetentionTargetOutcome> outcomes;

        if (requestedTargets.Count == 0)
        {
            var summary = await runner.RunAllAsync(timeoutCts.Token).ConfigureAwait(false);
            outcomes = summary.Outcomes;
        }
        else
        {
            var distinctNames = requestedTargets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var list = new List<RetentionTargetOutcome>(distinctNames.Count);

            foreach (var name in distinctNames)
            {
                list.Add(await runner.RunAsync(name, timeoutCts.Token).ConfigureAwait(false));
            }

            outcomes = list;
        }

        await context
            .WriteOutputAsync(
                HostCommandTable.Format([.. outcomes.Select(_Row)], rightAlignedColumn: 3),
                cancellationToken
            )
            .ConfigureAwait(false);

        return outcomes.Any(static o => o.Status == RetentionTargetStatus.Failed)
            ? HostCommandExitCodes.Failure
            : HostCommandExitCodes.Success;
    }

    private static HostCommandRow _Row(RetentionTargetOutcome outcome)
    {
        var count = outcome.DeletedCount.ToString(CultureInfo.InvariantCulture);
        var note = outcome.Status switch
        {
            RetentionTargetStatus.Failed => outcome.Error?.GetType().Name ?? "Failed",
            RetentionTargetStatus.Skipped => "Disabled.",
            _ when outcome.HasMore => "More eligible rows remain for the next pass.",
            _ => "",
        };

        return new([outcome.Name, outcome.Status.ToString(), count, HostCommandTable.Duration(outcome.Duration)], note);
    }
}
