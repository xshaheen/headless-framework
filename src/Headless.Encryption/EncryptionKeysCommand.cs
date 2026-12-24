// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Encryption;

/// <summary>
/// The <c>keys</c> verb of <c>RunHeadlessAsync</c>: lists a scope's key versions, rotates a scope's key, or retires an old
/// lookup-key version through <see cref="IDataKeyManager" />, so an operator never calls the key store by hand.
/// </summary>
internal sealed class EncryptionKeysCommand(
    IDataKeyManager manager,
    IDataKeyStore store,
    IOptions<EncryptionOptions> options
) : IHostCommand
{
    private const string _Host = "host";
    private const string _Scope = "scope";
    private const string _Kind = "kind";
    private const string _Version = "version";
    private const string _Force = "force";

    public static HostCommandSyntax Syntax { get; } =
        new(
            "keys",
            "Usage: keys list (--host | --scope <scope>)\n"
                + "       keys rotate (--host | --scope <scope>) --kind <lookup|data>\n"
                + "       keys retire (--host | --scope <scope>) --version <version> [--force]"
        )
        {
            Subcommands = ["list", "rotate", "retire"],
            RequiresSubcommand = true,
            Options =
            [
                // The host scope is the empty string, which a shell argument cannot carry reliably, so it has its own switch.
                new(_Host, "--host") { IsSwitch = true },
                new(_Scope, "--scope"),
                new(_Kind, "--kind")
                {
                    Subcommands = ["rotate"],
                    Accepts = static value => _ParseKind(value) is not null,
                    ValueDescription = "lookup or data",
                },
                new(_Version, "--version")
                {
                    Subcommands = ["retire"],
                    Accepts = static value => _ParseVersion(value) is not null,
                    ValueDescription = "a whole number above zero",
                },
                new(_Force, "--force") { Subcommands = ["retire"], IsSwitch = true },
            ],
        };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(context);

        var arguments = context.Arguments;

        if (arguments.Has(_Host) == arguments.Has(_Scope))
        {
            return await context
                .UsageErrorAsync("Pass exactly one of --host or --scope <scope>.", cancellationToken)
                .ConfigureAwait(false);
        }

        var scope = arguments.ValueOf(_Scope) ?? FieldContext.HostScope;

        if (arguments.Has(_Scope) && string.IsNullOrWhiteSpace(scope))
        {
            return await context
                .UsageErrorAsync(
                    "The keys option '--scope' needs a scope; use --host for the host scope.",
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // A scope the store would reject is a mistyped argument, not a failed run.
        try
        {
            DataKeyScope.Validate(scope, "--scope");
        }
        catch (ArgumentException exception)
        {
            return await context
                .UsageErrorAsync($"The keys option '--scope' is invalid: {exception.Message}", cancellationToken)
                .ConfigureAwait(false);
        }

        return arguments.Subcommand switch
        {
            "rotate" => await _RotateAsync(context, scope, cancellationToken).ConfigureAwait(false),
            "retire" => await _RetireAsync(context, scope, cancellationToken).ConfigureAwait(false),
            _ => await _ListAsync(context, scope, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<int> _ListAsync(HostCommandContext context, string scope, CancellationToken cancellationToken)
    {
        var keys = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);

        if (keys.Count == 0)
        {
            await context
                .WriteErrorAsync($"Scope {_Display(scope)} has no keys.\n", cancellationToken)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        // Counted only for old lookup versions, the ones an operator may retire, so the listing says which can go.
        var guards = context.Services.GetServices<ILookupKeyRetirementGuard>().ToList();
        var rows = new List<HostCommandRow>();

        var now = await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var keyCacheDuration = options.Value.KeyCacheDuration;

        foreach (var group in keys.GroupBy(static k => k.Kind).OrderBy(static g => g.Key))
        {
            var ordered = group.OrderBy(static k => k.Version).ToList();
            var active = ordered[^1].Version;

            foreach (var key in ordered)
            {
                var note = "";

                if (key.Kind == DataKeyKind.Lookup && key.Version != active)
                {
                    var superseding = DataKeyManager.FindSupersedingVersion(ordered, key.Version)!;
                    var earliestRetryAt = DataKeyManager.GetEarliestRetryAt(superseding, keyCacheDuration);
                    var waiting = now < earliestRetryAt;

                    if (guards.Count > 0)
                    {
                        var blocking = await DataKeyManager
                            .CountBlockingAsync(guards, scope, key.Version, cancellationToken)
                            .ConfigureAwait(false);

                        note = (blocking > 0, waiting) switch
                        {
                            (true, true) => string.Create(
                                CultureInfo.InvariantCulture,
                                $"Used by {blocking} stored index(es); can retire at {earliestRetryAt:O}."
                            ),
                            (true, false) => string.Create(
                                CultureInfo.InvariantCulture,
                                $"Used by {blocking} stored index(es)."
                            ),
                            (false, true) => $"Unused; can retire at {earliestRetryAt:O}.",
                            (false, false) => "Unused; can be retired.",
                        };
                    }
                    else if (waiting)
                    {
                        note = $"Can retire at {earliestRetryAt:O}.";
                    }
                }

                rows.Add(
                    new(
                        [
                            key.Kind.ToString(),
                            key.Version.ToString(CultureInfo.InvariantCulture),
                            key.Version == active ? "Active" : "Old",
                            key.CreatedAt.ToString("u", CultureInfo.InvariantCulture),
                        ],
                        note
                    )
                );
            }
        }

        await context.WriteOutputAsync(HostCommandTable.Format(rows), cancellationToken).ConfigureAwait(false);

        return HostCommandExitCodes.Success;
    }

    private async Task<int> _RotateAsync(HostCommandContext context, string scope, CancellationToken cancellationToken)
    {
        if (_ParseKind(context.Arguments.ValueOf(_Kind)) is not { } kind)
        {
            return await context
                .UsageErrorAsync("keys rotate needs --kind lookup or --kind data.", cancellationToken)
                .ConfigureAwait(false);
        }

        var keyId = await manager.RotateAsync(scope, kind, cancellationToken).ConfigureAwait(false);

        // Matched by the id the rotation returned, so a concurrent rotation cannot make this report another version.
        var keys = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);
        var rotated = keys.FirstOrDefault(k => k.KeyId == keyId);
        var version = rotated is null
            ? $"key {keyId}"
            : $"version {rotated.Version.ToString(CultureInfo.InvariantCulture)}";

        await context
            .WriteOutputAsync(
                $"{kind} key of scope {_Display(scope)} rotated: {version} is active.\n",
                cancellationToken
            )
            .ConfigureAwait(false);

        return HostCommandExitCodes.Success;
    }

    private async Task<int> _RetireAsync(HostCommandContext context, string scope, CancellationToken cancellationToken)
    {
        if (_ParseVersion(context.Arguments.ValueOf(_Version)) is not { } version)
        {
            return await context
                .UsageErrorAsync("keys retire needs --version <version>.", cancellationToken)
                .ConfigureAwait(false);
        }

        var display = $"Lookup key version {version.ToString(CultureInfo.InvariantCulture)} of scope {_Display(scope)}";

        // With no guard, nothing checks that rows no longer use the version, and a retirement cannot be undone, so
        // outside the allowed environments the operator confirms it, as 'resources purge' asks.
        if (
            !context.Arguments.Has(_Force)
            && !context.Services.GetServices<ILookupKeyRetirementGuard>().Any()
            && context.GetDestructiveRefusal(
                "'keys retire' with no ILookupKeyRetirementGuard registered to check that no row uses the version",
                "Register a guard, or pass --force to run it anyway"
            )
                is { } refusal
        )
        {
            await context.WriteErrorAsync(refusal + "\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        bool retired;

        try
        {
            retired = await manager
                .RetireAsync(scope, DataKeyKind.Lookup, version, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LookupKeyRetirementTooEarlyException exception)
        {
            await context.WriteErrorAsync(exception.Message + "\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Failure;
        }
        catch (LookupKeyInUseException exception)
        {
            await context.WriteErrorAsync(exception.Message + "\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Failure;
        }

        if (!retired)
        {
            await context
                .WriteErrorAsync(
                    $"{display} was not retired: the scope has no such version, or another retirement or a shred removed it first.\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Failure;
        }

        await context.WriteOutputAsync($"{display} retired.\n", cancellationToken).ConfigureAwait(false);

        return HostCommandExitCodes.Success;
    }

    private static DataKeyKind? _ParseKind(string? value) =>
        string.Equals(value, "lookup", StringComparison.OrdinalIgnoreCase) ? DataKeyKind.Lookup
        : string.Equals(value, "data", StringComparison.OrdinalIgnoreCase) ? DataKeyKind.Data
        : null;

    private static int? _ParseVersion(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0
            ? version
            : null;

    private static string _Display(string scope) => scope.Length == 0 ? "host" : $"'{scope}'";
}
