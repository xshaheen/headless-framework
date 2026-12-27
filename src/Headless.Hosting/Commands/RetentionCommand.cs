// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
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

        if (runner is RetentionRunner concreteRunner)
        {
            return await _RunConcreteAsync(context, concreteRunner, requestedTargets, cancellationToken)
                .ConfigureAwait(false);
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
        using var budget = BudgetedStep.CreateBudget(timeout, cancellationToken);

        var targetsToRun =
            requestedTargets.Count == 0
                ? registered
                : requestedTargets
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(name =>
                        registered.First(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
                    )
                    .ToList();

        var outcomes = new List<RetentionTargetOutcome>(targetsToRun.Count);

        foreach (var target in targetsToRun)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (requestedTargets.Count == 0 && !target.IsEnabled)
            {
                outcomes.Add(
                    new RetentionTargetOutcome
                    {
                        Name = target.Name,
                        Status = RetentionTargetStatus.Skipped,
                        Duration = TimeSpan.Zero,
                    }
                );
                continue;
            }

            if (budget.Token.IsCancellationRequested)
            {
                outcomes.Add(
                    new RetentionTargetOutcome
                    {
                        Name = target.Name,
                        Status = RetentionTargetStatus.Failed,
                        Duration = TimeSpan.Zero,
                        Error = new TimeoutException("The timeout elapsed before this retention target started."),
                    }
                );
                continue;
            }

            var started = Stopwatch.GetTimestamp();

            try
            {
                outcomes.Add(await runner.RunAsync(target.Name, budget.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException ex)
                when (!cancellationToken.IsCancellationRequested && budget.Token.IsCancellationRequested)
            {
                outcomes.Add(
                    new RetentionTargetOutcome
                    {
                        Name = target.Name,
                        Status = RetentionTargetStatus.Failed,
                        Duration = Stopwatch.GetElapsedTime(started),
                        Error = new TimeoutException(
                            "The timeout elapsed while this retention target was running.",
                            ex
                        ),
                    }
                );
            }
        }

        await context
            .WriteOutputAsync(
                HostCommandTable.Format([.. outcomes.Select(_Row)], rightAlignedColumn: 3),
                cancellationToken
            )
            .ConfigureAwait(false);

        return outcomes.Exists(static o => o.Status == RetentionTargetStatus.Failed)
            ? HostCommandExitCodes.Failure
            : HostCommandExitCodes.Success;
    }

    private static async Task<int> _RunConcreteAsync(
        HostCommandContext context,
        RetentionRunner runner,
        IReadOnlyList<string> requestedTargets,
        CancellationToken cancellationToken
    )
    {
        var arguments = context.Arguments;

        if (string.Equals(arguments.Subcommand, "list", StringComparison.Ordinal))
        {
            var probes = await runner.ProbeTargetsAsync(cancellationToken).ConfigureAwait(false);
            if (probes.Count == 0)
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

            var unknownList = requestedTargets
                .Where(name => !probes.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (unknownList.Count > 0)
            {
                await context
                    .WriteErrorAsync(
                        $"No retention target is named {string.Join(", ", unknownList)}.\n",
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return HostCommandExitCodes.Usage;
            }

            var selected = probes
                .Where(p =>
                    requestedTargets.Count == 0 || requestedTargets.Contains(p.Name, StringComparer.OrdinalIgnoreCase)
                )
                .ToList();

            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([
                        .. selected.Select(static p => new HostCommandRow(
                            [
                                p.Name,
                                p.Error is not null ? "Error"
                                : p.IsEnabled ? "Enabled"
                                : "Disabled",
                            ],
                            p.Error?.GetType().Name ?? ""
                        )),
                    ]),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return selected.Exists(static p => p.Error is not null)
                ? HostCommandExitCodes.Failure
                : HostCommandExitCodes.Success;
        }

        var timeout = arguments.Timeout ?? _DefaultTimeout;
        using var budget = BudgetedStep.CreateBudget(timeout, cancellationToken);

        if (requestedTargets.Count == 0)
        {
            var summary = await runner.RunAllWithBudgetAsync(budget.Token, cancellationToken).ConfigureAwait(false);

            if (summary.Outcomes.Count == 0)
            {
                await context
                    .WriteErrorAsync("No retention targets are registered.\n", cancellationToken)
                    .ConfigureAwait(false);

                return HostCommandExitCodes.Success;
            }

            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([.. summary.Outcomes.Select(_Row)], rightAlignedColumn: 3),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return summary.HasFailures ? HostCommandExitCodes.Failure : HostCommandExitCodes.Success;
        }

        var probesForNames = await runner.ProbeTargetsAsync(cancellationToken).ConfigureAwait(false);
        var unknownTargets = requestedTargets
            .Where(name => !probesForNames.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (unknownTargets.Count > 0)
        {
            await context
                .WriteErrorAsync(
                    $"No retention target is named {string.Join(", ", unknownTargets)}.\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        var distinctNames = requestedTargets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var namedOutcomes = new List<RetentionTargetOutcome>(distinctNames.Count);

        foreach (var name in distinctNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (budget.Token.IsCancellationRequested)
            {
                namedOutcomes.Add(
                    new RetentionTargetOutcome
                    {
                        Name = name,
                        Status = RetentionTargetStatus.Failed,
                        Duration = TimeSpan.Zero,
                        Error = new TimeoutException("The timeout elapsed before this retention target started."),
                    }
                );
                continue;
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                namedOutcomes.Add(await runner.RunAsync(name, budget.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException ex)
                when (!cancellationToken.IsCancellationRequested && budget.Token.IsCancellationRequested)
            {
                namedOutcomes.Add(
                    new RetentionTargetOutcome
                    {
                        Name = name,
                        Status = RetentionTargetStatus.Failed,
                        Duration = Stopwatch.GetElapsedTime(started),
                        Error = new TimeoutException(
                            "The timeout elapsed while this retention target was running.",
                            ex
                        ),
                    }
                );
            }
        }

        await context
            .WriteOutputAsync(
                HostCommandTable.Format([.. namedOutcomes.Select(_Row)], rightAlignedColumn: 3),
                cancellationToken
            )
            .ConfigureAwait(false);

        return namedOutcomes.Exists(static o => o.Status == RetentionTargetStatus.Failed)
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
            _ when outcome.FailedSideEffects > 0 && outcome.HasMore =>
                $"{outcome.FailedSideEffects.ToString(CultureInfo.InvariantCulture)} side-effect cleanup failure(s); more eligible rows remain.",
            _ when outcome.FailedSideEffects > 0 =>
                $"{outcome.FailedSideEffects.ToString(CultureInfo.InvariantCulture)} side-effect cleanup failure(s).",
            _ when outcome.HasMore => "More eligible rows remain for the next pass.",
            _ => "",
        };

        return new([outcome.Name, outcome.Status.ToString(), count, HostCommandTable.Duration(outcome.Duration)], note);
    }
}
