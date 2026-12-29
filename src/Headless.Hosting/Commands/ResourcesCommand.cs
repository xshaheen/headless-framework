// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>The <c>resources</c> verb of <c>RunHeadlessAsync</c>: runs one operation over the selected resources and prints a report.</summary>
internal sealed class ResourcesCommand : IHostCommand
{
    private const string _Force = "force";

    private static readonly Dictionary<string, ResourceOperation?> _Operations = new(StringComparer.Ordinal)
    {
        ["provision"] = ResourceOperation.Provision,
        ["verify"] = ResourceOperation.Verify,
        ["purge"] = ResourceOperation.Purge,
        ["delete"] = ResourceOperation.Delete,
        ["status"] = ResourceOperation.Status,

        // Lists the resources without running anything.
        ["list"] = null,
    };

    public static HostCommandSyntax Syntax { get; } =
        new(
            "resources",
            "Usage: resources <provision|verify|purge|delete|status|list> [-k|--kind <kind>]... [-n|--name <name>]... "
                + "[--timeout <seconds>] [--force]"
        )
        {
            Subcommands = [.. _Operations.Keys],

            // No default subcommand: a bare 'resources' that changed state would surprise an operator reading a deploy script.
            RequiresSubcommand = true,
            Options =
            [
                new("kind", "-k", "--kind") { AllowsRepeat = true },
                new("name", "-n", "--name") { AllowsRepeat = true },
                new(HostCommandOption.TimeoutName, "--timeout")
                {
                    Subcommands = ["provision", "verify", "purge", "delete", "status"],
                    Accepts = HostCommandOption.Timeout.Accepts,
                    ValueDescription = HostCommandOption.Timeout.ValueDescription,
                },
                new(_Force, "--force") { Subcommands = ["purge", "delete"], IsSwitch = true },
            ],
        };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;
        var subcommand = arguments.Subcommand!;
        var operation = _Operations[subcommand];

        // Purge and delete remove data, so outside the allowed environments they run only when the operator says so
        // explicitly: a production-like environment refuses them whatever it is named.
        if (
            operation is ResourceOperation.Purge or ResourceOperation.Delete
            && !arguments.Has(_Force)
            && context.GetDestructiveRefusal($"'resources {subcommand}'", "Pass --force to run it anyway")
                is { } refusal
        )
        {
            await context.WriteErrorAsync(refusal + "\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        var kinds = arguments.ValuesOf("kind");
        var names = arguments.ValuesOf("name");

        // Exact names, case-insensitive: any listed value of one flag matches, and both flags must match.
        var resources = await ResourceProvisioningRunner
            .GetProvisionersAsync(context.Services, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<IResourceProvisioner> selected =
        [
            .. resources.Where(r =>
                (kinds.Count == 0 || kinds.Contains(r.Kind, StringComparer.OrdinalIgnoreCase))
                && (names.Count == 0 || names.Contains(r.Name, StringComparer.OrdinalIgnoreCase))
            ),
        ];

        if (selected.Count == 0)
        {
            // Nothing registered is a valid host; filters that match nothing are a mistyped deploy step.
            var noFilters = kinds.Count == 0 && names.Count == 0;
            await context
                .WriteErrorAsync(
                    noFilters
                        ? "No resource provisioners are registered.\n"
                        : "No resource provisioner matches the --kind and --name filters.\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return noFilters ? HostCommandExitCodes.Success : HostCommandExitCodes.Usage;
        }

        if (operation is not { } run)
        {
            await context
                .WriteOutputAsync(
                    HostCommandTable.Format([
                        .. selected.Select(static r => new HostCommandRow([r.Kind, r.Name], _Limits(r))),
                    ]),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        // No default budget: a resource's own timeouts (the schema runner's lock wait and DDL timeout) govern unless
        // the operator bounds the whole run.
        var outcomes = await ResourceProvisioningRunner
            .RunAsync(selected, run, arguments.Timeout, cancellationToken)
            .ConfigureAwait(false);
        await context
            .WriteOutputAsync(
                HostCommandTable.Format([.. outcomes.Select(_Row)], rightAlignedColumn: 3),
                cancellationToken
            )
            .ConfigureAwait(false);

        return outcomes.Any(static outcome => outcome.IsFailure)
            ? HostCommandExitCodes.Failure
            : HostCommandExitCodes.Success;
    }

    private static string _Limits(IResourceProvisioner provisioner) =>
        (provisioner.CanPurge, provisioner.CanDelete) switch
        {
            (true, true) => "",
            (false, true) => "Cannot purge.",
            (true, false) => "Cannot delete.",
            _ => "Cannot purge or delete.",
        };

    private static HostCommandRow _Row(ResourceOutcome outcome) =>
        new(
            [
                outcome.Resource.Kind,
                outcome.Resource.Name,
                outcome.Status.ToString(),
                HostCommandTable.Duration(outcome.Duration),
            ],
            outcome.Status switch
            {
                ResourceOutcomeStatus.Ok => "",
                ResourceOutcomeStatus.Unsupported => "Not supported by this resource.",
                _ => outcome.Error?.Message ?? "",
            },
            [.. outcome.Properties.Select(static p => $"{p.Key}: {p.Value}")]
        );
}
