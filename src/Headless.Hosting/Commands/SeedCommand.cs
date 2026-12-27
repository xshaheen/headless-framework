// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>The <c>seed</c> verb of <c>RunHeadlessAsync</c>: runs, verifies, or lists the registered seeders and prints a report.</summary>
internal sealed class SeedCommand : IHostCommand
{
    private static readonly TimeSpan _DefaultTimeout = TimeSpan.FromMinutes(5);

    public static HostCommandSyntax Syntax { get; } =
        new("seed", "Usage: seed [verify|list] [-n|--name <seeder>]... [--timeout <seconds>]")
        {
            Subcommands = ["verify", "list"],
            Options =
            [
                new("name", "-n", "--name") { AllowsRepeat = true },
                new(HostCommandOption.TimeoutName, "--timeout")
                {
                    Subcommands = ["verify"],
                    AppliesToBareVerb = true,
                    Accepts = HostCommandOption.Timeout.Accepts,
                    ValueDescription = HostCommandOption.Timeout.ValueDescription,
                },
            ],
        };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;
        var names = arguments.ValuesOf("name");

        var registered = await SeedRunner.PlanAsync(context.Services).ConfigureAwait(false);
        var unknown = names
            .Where(n => !registered.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (unknown.Count > 0)
        {
            await context
                .WriteErrorAsync($"No seeder is named {string.Join(", ", unknown)}.\n", cancellationToken)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        if (registered.Count == 0)
        {
            await context.WriteErrorAsync("No seeders are registered.\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        IReadOnlyList<PlannedSeeder> seeders =
        [
            .. registered.Where(s => names.Count == 0 || names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)),
        ];

        if (string.Equals(arguments.Subcommand, "verify", StringComparison.Ordinal))
        {
            var verifications = await SeedRunner
                .VerifyAsync(context.Services, seeders, arguments.Timeout ?? _DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([.. verifications.Select(_Row)], rightAlignedColumn: 2),
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Unknown is not a failure: a seeder that cannot tell must not fail a deployment that seeded correctly.
            return verifications.Any(static v => v.Error is not null || v.State == SeedState.Stale)
                ? HostCommandExitCodes.Failure
                : HostCommandExitCodes.Success;
        }

        if (arguments.Subcommand is not null)
        {
            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([.. seeders.Select(static s => new HostCommandRow([s.Name]))]),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        var outcomes = await SeedRunner
            .RunAsync(context.Services, seeders, arguments.Timeout ?? _DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        await context
            .WriteOutputAsync(
                HostCommandTable.Format([.. outcomes.Select(_Row)], rightAlignedColumn: 2),
                cancellationToken
            )
            .ConfigureAwait(false);

        return outcomes.Any(static o => o.Status == SeedOutcomeStatus.Failed)
            ? HostCommandExitCodes.Failure
            : HostCommandExitCodes.Success;
    }

    private static HostCommandRow _Row(SeedVerification verification) =>
        new(
            [
                verification.Name,
                verification.Error is null ? verification.State.ToString() : "Failed",
                HostCommandTable.Duration(verification.Duration),
            ],
            verification switch
            {
                { Error: { } error } => error.Message,
                { State: SeedState.Stale } => "The store does not hold what the code declares. Run 'seed'.",
                { State: SeedState.Unknown } => "This seeder cannot tell.",
                _ => "",
            }
        );

    private static HostCommandRow _Row(SeedOutcome outcome) =>
        new(
            [outcome.Name, outcome.Status.ToString(), HostCommandTable.Duration(outcome.Duration)],
            outcome.Status switch
            {
                SeedOutcomeStatus.Failed => outcome.Error?.Message ?? "",
                SeedOutcomeStatus.Skipped => "Not run: an earlier seeder failed.",
                _ => "",
            }
        );
}
