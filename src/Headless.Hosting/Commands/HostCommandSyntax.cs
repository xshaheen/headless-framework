// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Checks;

namespace Headless.Hosting;

/// <summary>
/// What an <see cref="IHostCommand" /> accepts after its verb: an optional or required subcommand, then options. Every
/// verb parses the same way, so an operator learns one command line.
/// </summary>
/// <remarks>
/// <para>
/// A first argument that does not start with <c>-</c> is the subcommand, and must be one of <see cref="Subcommands" />.
/// Every later argument is <c>-h</c> or <c>--help</c>, an option's flag followed by its value, or a switch. An option
/// that does not apply to the subcommand, a repeated option that does not allow repeats, a missing value, and a value
/// that starts with <c>-</c> are usage errors, so a mistyped deploy step fails instead of running with a default.
/// </para>
/// <para>
/// <c>--help</c> wins over every other check except an unknown subcommand or option, so it works without a subcommand
/// and on a host whose configuration does not validate.
/// </para>
/// </remarks>
public sealed class HostCommandSyntax
{
    /// <summary>Initializes a new instance of the <see cref="HostCommandSyntax" /> class.</summary>
    /// <param name="verb">
    /// The first process argument that selects the command, matched case-sensitively. One argument that does not start
    /// with <c>-</c>.
    /// </param>
    /// <param name="usage">The usage text printed for <c>--help</c> and after a usage error, such as <c>Usage: keys list</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="verb" /> or <paramref name="usage" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="verb" /> is empty, holds white space, or starts with <c>-</c>, or <paramref name="usage" /> is empty.
    /// </exception>
    public HostCommandSyntax(string verb, string usage)
    {
        Argument.IsNotNullOrWhiteSpace(verb);
        Argument.IsNotNullOrWhiteSpace(usage);

        if (verb.Any(char.IsWhiteSpace) || verb.StartsWith('-', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The host verb '{verb}' must be one argument that does not start with '-'.",
                nameof(verb)
            );
        }

        Verb = verb;
        Usage = usage;
    }

    /// <summary>Gets the first process argument that selects the command.</summary>
    public string Verb { get; }

    /// <summary>Gets the usage text printed for <c>--help</c> and after a usage error.</summary>
    public string Usage { get; }

    /// <summary>Gets the subcommands the verb accepts, matched case-sensitively. Empty when it takes none.</summary>
    public IReadOnlyList<string> Subcommands { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether a subcommand is required. Require one when running the bare verb would change
    /// state, so an operator never runs it by accident.
    /// </summary>
    public bool RequiresSubcommand { get; init; }

    /// <summary>Gets the options and switches the verb accepts.</summary>
    public IReadOnlyList<HostCommandOption> Options { get; init; } = [];

    /// <summary>Parses the arguments after the verb.</summary>
    /// <param name="args">The process arguments after the verb.</param>
    /// <param name="arguments">The parsed arguments, when parsing succeeds.</param>
    /// <param name="error">Why the arguments are invalid, when parsing fails.</param>
    /// <returns><see langword="true" /> when the arguments are valid or ask for help; otherwise <see langword="false" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="args" /> is <see langword="null" />.</exception>
    public bool TryParse(
        IReadOnlyList<string> args,
        [NotNullWhen(true)] out HostCommandArguments? arguments,
        [NotNullWhen(false)] out string? error
    )
    {
        Argument.IsNotNull(args);

        arguments = null;
        error = null;
        string? subcommand = null;
        var help = false;
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var index = 0;

        if (args.Count > 0 && !args[0].StartsWith('-', StringComparison.Ordinal))
        {
            if (!Subcommands.Contains(args[0], StringComparer.Ordinal))
            {
                error = $"Unknown {Verb} command '{args[0]}'.";

                return false;
            }

            subcommand = args[0];
            index = 1;
        }

        for (; index < args.Count; index++)
        {
            var flag = args[index];

            if (flag is "-h" or "--help")
            {
                help = true;

                continue;
            }

            var option = Options.FirstOrDefault(o =>
                o.Flags.Contains(flag, StringComparer.Ordinal) && o.AppliesTo(subcommand)
            );

            // An option that does not apply would otherwise be ignored, and the operator would believe it took effect.
            if (option is null)
            {
                error = subcommand is null
                    ? $"Unknown {Verb} option '{flag}'."
                    : $"Unknown {Verb} {subcommand} option '{flag}'.";

                return false;
            }

            if (values.TryGetValue(option.Name, out var seen) && !option.AllowsRepeat)
            {
                error = $"The {Verb} option '{flag}' is given more than once.";

                return false;
            }

            if (seen is null)
            {
                values[option.Name] = seen = [];
            }

            if (option.IsSwitch)
            {
                seen.Add("");

                continue;
            }

            // A value that looks like a flag is a missing value, not a scope named '--host'.
            if (index + 1 >= args.Count || args[index + 1].StartsWith('-', StringComparison.Ordinal))
            {
                error = $"The {Verb} option '{flag}' needs a value.";

                return false;
            }

            var value = args[++index];

            if (option.Accepts?.Invoke(value) == false)
            {
                error =
                    $"The {Verb} option '{flag}' needs {option.ValueDescription ?? "a valid value"}, not '{value}'.";

                return false;
            }

            seen.Add(value);
        }

        if (!help && RequiresSubcommand && subcommand is null)
        {
            error = "A subcommand is required.";

            return false;
        }

        arguments = new HostCommandArguments(this, subcommand, help, values);

        return true;
    }
}

/// <summary>An option or switch of a <see cref="HostCommandSyntax" />.</summary>
public sealed class HostCommandOption
{
    /// <summary>Initializes a new instance of the <see cref="HostCommandOption" /> class.</summary>
    /// <param name="name">The name its values are read by, such as <c>kind</c>.</param>
    /// <param name="flags">Every flag that selects it, such as <c>-k</c> and <c>--kind</c>; each starts with <c>-</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> or <paramref name="flags" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name" /> is empty, <paramref name="flags" /> is empty, or a flag does not start with <c>-</c> or is
    /// <c>-h</c> or <c>--help</c>.
    /// </exception>
    public HostCommandOption(string name, params IReadOnlyList<string> flags)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsNotNullOrEmpty(flags);

        foreach (var flag in flags)
        {
            if (
                string.IsNullOrWhiteSpace(flag)
                || !flag.StartsWith('-', StringComparison.Ordinal)
                || flag is "-h" or "--help"
            )
            {
                throw new ArgumentException(
                    $"The flag '{flag}' must start with '-' and must not be -h or --help.",
                    nameof(flags)
                );
            }
        }

        Name = name;
        Flags = flags;
    }

    /// <summary>
    /// Gets the shared <c>--timeout &lt;seconds&gt;</c> option: a whole number of seconds from 1 to 4,294,967, read
    /// with <see cref="HostCommandArguments.Timeout" />.
    /// </summary>
    public static HostCommandOption Timeout { get; } =
        new(TimeoutName, "--timeout")
        {
            Accepts = static value => TryParseSeconds(value, out _),
            ValueDescription = "a whole number of seconds between 1 and 4294967",
        };

    /// <summary>Gets the name its values are read by.</summary>
    public string Name { get; }

    /// <summary>Gets every flag that selects it.</summary>
    public IReadOnlyList<string> Flags { get; }

    /// <summary>Gets a value indicating whether it takes no value, such as <c>--force</c>.</summary>
    public bool IsSwitch { get; init; }

    /// <summary>
    /// Gets a value indicating whether it may be given more than once, each value kept, such as <c>--name</c> filters.
    /// </summary>
    public bool AllowsRepeat { get; init; }

    /// <summary>
    /// Gets the subcommands it applies to, or <see langword="null" /> when it applies to every subcommand and to the bare
    /// verb.
    /// </summary>
    public IReadOnlyList<string>? Subcommands { get; init; }

    /// <summary>Gets a check its value must pass, or <see langword="null" /> to accept any value.</summary>
    public Func<string, bool>? Accepts { get; init; }

    /// <summary>
    /// Gets what <see cref="Accepts" /> expects, printed in the usage error, such as <c>lookup or data</c>.
    /// </summary>
    public string? ValueDescription { get; init; }

    internal const string TimeoutName = "timeout";

    // CancellationTokenSource.CancelAfter rejects delays above uint.MaxValue - 1 ms (4,294,967,294 ms).
    internal const int MaxTimeoutSeconds = 4_294_967;

    internal bool AppliesToBareVerb { get; init; }

    internal bool AppliesTo(string? subcommand) =>
        Subcommands is null
        || (subcommand is null ? AppliesToBareVerb : Subcommands.Contains(subcommand, StringComparer.Ordinal));

    internal static bool TryParseSeconds(string value, out TimeSpan timeout)
    {
        var valid =
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is > 0 and <= MaxTimeoutSeconds;
        timeout = valid ? TimeSpan.FromSeconds(seconds) : default;

        return valid;
    }
}

/// <summary>What the arguments after a verb asked for, parsed by <see cref="HostCommandSyntax.TryParse" />.</summary>
public sealed class HostCommandArguments
{
    private readonly Dictionary<string, List<string>> _values;

    internal HostCommandArguments(
        HostCommandSyntax syntax,
        string? subcommand,
        bool isHelp,
        Dictionary<string, List<string>> values
    )
    {
        Syntax = syntax;
        Subcommand = subcommand;
        IsHelp = isHelp;
        _values = values;
    }

    /// <summary>Gets the syntax the arguments were parsed against.</summary>
    public HostCommandSyntax Syntax { get; }

    /// <summary>Gets the subcommand, or <see langword="null" /> when none was given.</summary>
    public string? Subcommand { get; }

    /// <summary>Gets a value indicating whether <c>-h</c> or <c>--help</c> was given.</summary>
    public bool IsHelp { get; }

    /// <summary>Gets the <see cref="HostCommandOption.Timeout" /> value, or <see langword="null" /> when it was not given.</summary>
    public TimeSpan? Timeout =>
        ValueOf(HostCommandOption.TimeoutName) is { } value && HostCommandOption.TryParseSeconds(value, out var timeout)
            ? timeout
            : null;

    /// <summary>Returns whether the option or switch named <paramref name="name" /> was given.</summary>
    /// <param name="name">The option's <see cref="HostCommandOption.Name" />.</param>
    /// <returns><see langword="true" /> when it was given at least once.</returns>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>Returns every value given for the option named <paramref name="name" />, in order.</summary>
    /// <param name="name">The option's <see cref="HostCommandOption.Name" />.</param>
    /// <returns>The values; empty when it was not given.</returns>
    public IReadOnlyList<string> ValuesOf(string name) => _values.TryGetValue(name, out var values) ? values : [];

    /// <summary>Returns the value given for the option named <paramref name="name" />.</summary>
    /// <param name="name">The option's <see cref="HostCommandOption.Name" />.</param>
    /// <returns>The last value given, or <see langword="null" /> when it was not given.</returns>
    public string? ValueOf(string name) => _values.TryGetValue(name, out var values) ? values[^1] : null;
}
