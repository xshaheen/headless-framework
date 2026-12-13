// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Encryption;

/// <summary>
/// The <c>keys</c> verb of <c>RunHeadlessAsync</c>: lists a scope's key versions, rotates a scope's key, or retires an old
/// lookup-key version through <see cref="IDataKeyManager" />, so an operator never calls the key store by hand.
/// </summary>
internal sealed class EncryptionKeysCommand(IDataKeyManager manager, IDataKeyStore store) : IHostCommand
{
    public const string Name = "keys";

    private const string _Usage =
        "Usage: keys list (--host | --scope <scope>)\n"
        + "       keys rotate (--host | --scope <scope>) --kind <lookup|data>\n"
        + "       keys retire (--host | --scope <scope>) --version <version>";

    private const int _ExitSuccess = 0;
    private const int _ExitFailure = 1;
    private const int _ExitUsage = 2;

    private static readonly Dictionary<string, string[]> _OptionsBySubcommand = new(StringComparer.Ordinal)
    {
        ["list"] = ["--host", "--scope"],
        ["rotate"] = ["--host", "--scope", "--kind"],
        ["retire"] = ["--host", "--scope", "--version"],
    };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(context);

        // Help as the only argument, or as a flag after the subcommand; never taken from an option's value.
        KeysArguments? parsed = null;

        if (context.Arguments is not ["-h" or "--help"])
        {
            if (!_TryParse(context.Arguments, out var arguments, out var error))
            {
                await _WriteAsync(context.Error, $"{error}\n{_Usage}\n", cancellationToken).ConfigureAwait(false);

                return _ExitUsage;
            }

            parsed = arguments;
        }

        if (parsed?.Help != false)
        {
            await _WriteAsync(context.Output, _Usage + "\n", cancellationToken).ConfigureAwait(false);

            return _ExitSuccess;
        }

        return parsed.Subcommand switch
        {
            "rotate" => await _RotateAsync(context, parsed, cancellationToken).ConfigureAwait(false),
            "retire" => await _RetireAsync(context, parsed, cancellationToken).ConfigureAwait(false),
            _ => await _ListAsync(context, parsed.Scope, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<int> _ListAsync(HostCommandContext context, string scope, CancellationToken cancellationToken)
    {
        var keys = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);

        if (keys.Count == 0)
        {
            await _WriteAsync(context.Error, $"Scope {_Display(scope)} has no keys.\n", cancellationToken)
                .ConfigureAwait(false);

            return _ExitSuccess;
        }

        // Counted only for old lookup versions, the ones an operator may retire, so the listing says which can go.
        var guards = context.Services.GetServices<ILookupKeyRetirementGuard>().ToList();
        var rows = new List<string[]>();

        foreach (var group in keys.GroupBy(static k => k.Kind).OrderBy(static g => g.Key))
        {
            var active = group.Max(static k => k.Version);

            foreach (var key in group.OrderBy(static k => k.Version))
            {
                var state = key.Version == active ? "Active" : "Old";
                var note = "";

                if (key.Kind == DataKeyKind.Lookup && key.Version != active && guards.Count > 0)
                {
                    var blocking = 0;

                    foreach (var guard in guards)
                    {
                        blocking += await guard
                            .CountBlockingAsync(scope, key.Version, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    note =
                        blocking == 0
                            ? "Unused; can be retired."
                            : string.Create(CultureInfo.InvariantCulture, $"Used by {blocking} stored index(es).");
                }

                rows.Add([
                    key.Kind.ToString(),
                    key.Version.ToString(CultureInfo.InvariantCulture),
                    state,
                    key.CreatedAt.ToString("u", CultureInfo.InvariantCulture),
                    note,
                ]);
            }
        }

        await _WriteAsync(context.Output, _Format(rows), cancellationToken).ConfigureAwait(false);

        return _ExitSuccess;
    }

    private async Task<int> _RotateAsync(
        HostCommandContext context,
        KeysArguments parsed,
        CancellationToken cancellationToken
    )
    {
        if (parsed.Kind is not { } kind)
        {
            await _WriteAsync(
                    context.Error,
                    $"keys rotate needs --kind lookup or --kind data.\n{_Usage}\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return _ExitUsage;
        }

        await manager.RotateAsync(parsed.Scope, kind, cancellationToken).ConfigureAwait(false);

        var active = await store.GetActiveAsync(parsed.Scope, kind, cancellationToken).ConfigureAwait(false);
        var version = active?.Version.ToString(CultureInfo.InvariantCulture) ?? "?";

        await _WriteAsync(
                context.Output,
                $"{kind} key of scope {_Display(parsed.Scope)} rotated: version {version} is active.\n",
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ExitSuccess;
    }

    private async Task<int> _RetireAsync(
        HostCommandContext context,
        KeysArguments parsed,
        CancellationToken cancellationToken
    )
    {
        if (parsed.Version is not { } version)
        {
            await _WriteAsync(context.Error, $"keys retire needs --version <version>.\n{_Usage}\n", cancellationToken)
                .ConfigureAwait(false);

            return _ExitUsage;
        }

        bool retired;

        try
        {
            retired = await manager
                .RetireAsync(parsed.Scope, DataKeyKind.Lookup, version, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LookupKeyInUseException exception)
        {
            await _WriteAsync(context.Error, exception.Message + "\n", cancellationToken).ConfigureAwait(false);

            return _ExitFailure;
        }

        if (!retired)
        {
            await _WriteAsync(
                    context.Error,
                    $"Lookup key version {version.ToString(CultureInfo.InvariantCulture)} of scope {_Display(parsed.Scope)} was not retired: the scope has no such version, or another retirement or a shred removed it first.\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return _ExitFailure;
        }

        await _WriteAsync(
                context.Output,
                $"Lookup key version {version.ToString(CultureInfo.InvariantCulture)} of scope {_Display(parsed.Scope)} retired.\n",
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ExitSuccess;
    }

    private static bool _TryParse(IReadOnlyList<string> args, out KeysArguments parsed, out string error)
    {
        parsed = new KeysArguments();
        error = "";

        if (args.Count == 0 || !_OptionsBySubcommand.TryGetValue(args[0], out var allowed))
        {
            error = args.Count == 0 ? "A subcommand is required." : $"Unknown keys command '{args[0]}'.";

            return false;
        }

        parsed.Subcommand = args[0];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? scope = null;

        for (var index = 1; index < args.Count; index++)
        {
            var flag = args[index];

            if (flag is "-h" or "--help")
            {
                parsed.Help = true;

                continue;
            }

            // An option that does not apply would otherwise be ignored, and the operator would believe it took effect.
            if (!allowed.Contains(flag, StringComparer.Ordinal))
            {
                error = $"Unknown keys {parsed.Subcommand} option '{flag}'.";

                return false;
            }

            if (!seen.Add(flag))
            {
                error = $"The keys option '{flag}' is given more than once.";

                return false;
            }

            if (string.Equals(flag, "--host", StringComparison.Ordinal))
            {
                continue;
            }

            // A value that looks like a flag is a missing value, not a scope named '--host'.
            if (index + 1 >= args.Count || args[index + 1].StartsWith('-'))
            {
                error = $"The keys option '{flag}' needs a value.";

                return false;
            }

            var value = args[++index];

            switch (flag)
            {
                case "--scope":
                    scope = value;

                    break;
                case "--kind" when string.Equals(value, "lookup", StringComparison.OrdinalIgnoreCase):
                    parsed.Kind = DataKeyKind.Lookup;

                    break;
                case "--kind" when string.Equals(value, "data", StringComparison.OrdinalIgnoreCase):
                    parsed.Kind = DataKeyKind.Data;

                    break;
                case "--kind":
                    error = $"The keys option '--kind' takes lookup or data, not '{value}'.";

                    return false;
                default:
                    if (
                        !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                        || version <= 0
                    )
                    {
                        error = $"The keys option '--version' needs a whole number above zero, not '{value}'.";

                        return false;
                    }

                    parsed.Version = version;

                    break;
            }
        }

        if (parsed.Help)
        {
            return true;
        }

        // The host scope is the empty string, which a shell argument cannot carry reliably, so it has its own switch.
        if (seen.Contains("--host") == seen.Contains("--scope"))
        {
            error = "Pass exactly one of --host or --scope <scope>.";

            return false;
        }

        if (scope is not null && string.IsNullOrWhiteSpace(scope))
        {
            error = "The keys option '--scope' needs a scope; use --host for the host scope.";

            return false;
        }

        parsed.Scope = scope ?? FieldContext.HostScope;

        return true;
    }

    private static string _Display(string scope) => scope.Length == 0 ? "host" : $"'{scope}'";

    // Aligned columns, one key per line, each line ending the same way on every platform.
    private static string _Format(List<string[]> rows)
    {
        var widths = new int[rows[0].Length];

        foreach (var row in rows)
        {
            for (var column = 0; column < row.Length; column++)
            {
                widths[column] = Math.Max(widths[column], row[column].Length);
            }
        }

        var builder = new StringBuilder();
        var line = new StringBuilder();

        foreach (var row in rows)
        {
            line.Clear();

            for (var column = 0; column < row.Length; column++)
            {
                if (column > 0)
                {
                    line.Append("  ");
                }

                line.Append(row[column].PadRight(widths[column]));
            }

            // An empty last column would leave padding at the line's end.
            builder.Append(line.ToString().TrimEnd()).Append('\n');
        }

        return builder.ToString();
    }

    private static async Task _WriteAsync(TextWriter writer, string text, CancellationToken cancellationToken)
    {
        await writer.WriteAsync(text).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class KeysArguments
    {
        public string Subcommand { get; set; } = "";

        public string Scope { get; set; } = "";

        public DataKeyKind? Kind { get; set; }

        public int? Version { get; set; }

        public bool Help { get; set; }
    }
}
