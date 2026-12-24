// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Hosting;

/// <summary>
/// A verb of <c>RunHeadlessAsync</c>: an operator step that runs against the host's services and configuration without
/// starting the host, such as provisioning resources or rotating keys.
/// </summary>
/// <remarks>
/// <para>
/// Register one with <c>AddHostCommand&lt;TCommand&gt;()</c>. When the process's first argument equals
/// <see cref="Syntax" />'s verb, <c>RunHeadlessAsync</c> parses the remaining arguments against <see cref="Syntax" />,
/// answers a usage error or <c>--help</c> itself, then runs the startup validation a real start runs, resolves the
/// command from a new scope, and calls <see cref="RunAsync" /> instead of running the host.
/// </para>
/// <para>
/// Write the result to <see cref="HostCommandContext.Output" /> and diagnostics to
/// <see cref="HostCommandContext.Error" />. Return a <see cref="HostCommandExitCodes" /> value. An exception the command
/// throws is printed as <c>&lt;verb&gt; failed: &lt;message&gt;</c> and exits 1.
/// </para>
/// </remarks>
[PublicAPI]
public interface IHostCommand
{
    /// <summary>Gets the verb, its usage line, and the subcommands and options it accepts.</summary>
    static abstract HostCommandSyntax Syntax { get; }

    /// <summary>Runs the command.</summary>
    /// <param name="context">The parsed arguments, the scope's services, and the output streams.</param>
    /// <param name="cancellationToken">Abandons the command.</param>
    /// <returns>The process exit code, one of <see cref="HostCommandExitCodes" />.</returns>
    Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken);
}

/// <summary>The exit codes every host verb returns.</summary>
[PublicAPI]
public static class HostCommandExitCodes
{
    /// <summary>The command did what it was asked.</summary>
    public const int Success = 0;

    /// <summary>The command ran and failed, or refused, such as a failed resource or a key still in use.</summary>
    public const int Failure = 1;

    /// <summary>The arguments were invalid, or matched nothing.</summary>
    public const int Usage = 2;
}

/// <summary>What one <see cref="IHostCommand" /> run receives.</summary>
/// <param name="arguments">The arguments after the verb, already parsed against the command's syntax.</param>
/// <param name="services">The services of the scope the command was resolved from.</param>
/// <param name="output">Standard output, reserved for the command's result.</param>
/// <param name="error">Standard error, for diagnostics and usage errors.</param>
[PublicAPI]
public sealed class HostCommandContext(
    HostCommandArguments arguments,
    IServiceProvider services,
    TextWriter output,
    TextWriter error
)
{
    /// <summary>Gets the arguments after the verb, parsed against the command's syntax.</summary>
    public HostCommandArguments Arguments { get; } = Argument.IsNotNull(arguments);

    /// <summary>Gets the services of the scope the command was resolved from.</summary>
    public IServiceProvider Services { get; } = Argument.IsNotNull(services);

    /// <summary>Gets standard output, reserved for the command's result.</summary>
    public TextWriter Output { get; } = Argument.IsNotNull(output);

    /// <summary>Gets standard error, for diagnostics and usage errors.</summary>
    public TextWriter Error { get; } = Argument.IsNotNull(error);

    /// <summary>Writes <paramref name="text" /> to <see cref="Output" /> and flushes it.</summary>
    /// <param name="text">The text, ending with <c>\n</c> when it is a whole line.</param>
    /// <param name="cancellationToken">Abandons the write.</param>
    /// <returns>A task that completes when the text is flushed.</returns>
    public Task WriteOutputAsync(string text, CancellationToken cancellationToken) =>
        HostCommandLine.WriteAsync(Output, text, cancellationToken);

    /// <summary>Writes <paramref name="text" /> to <see cref="Error" /> and flushes it.</summary>
    /// <param name="text">The text, ending with <c>\n</c> when it is a whole line.</param>
    /// <param name="cancellationToken">Abandons the write.</param>
    /// <returns>A task that completes when the text is flushed.</returns>
    public Task WriteErrorAsync(string text, CancellationToken cancellationToken) =>
        HostCommandLine.WriteAsync(Error, text, cancellationToken);

    /// <summary>
    /// Writes <paramref name="message" /> and the command's usage to <see cref="Error" />, for an argument error the
    /// syntax cannot express, such as two options that exclude each other.
    /// </summary>
    /// <param name="message">What is wrong with the arguments.</param>
    /// <param name="cancellationToken">Abandons the write.</param>
    /// <returns><see cref="HostCommandExitCodes.Usage" />.</returns>
    public async Task<int> UsageErrorAsync(string message, CancellationToken cancellationToken)
    {
        await WriteErrorAsync($"{message}\n{Arguments.Syntax.Usage}\n", cancellationToken).ConfigureAwait(false);

        return HostCommandExitCodes.Usage;
    }

    /// <summary>
    /// Returns why a data-deleting operation must not run in this host's environment without explicit confirmation, or
    /// <see langword="null" /> when it may run.
    /// </summary>
    /// <remarks>
    /// The environments in <c>ResourceProvisioningOptions.DestructiveEnvironments</c> (Development and Test by default)
    /// allow it; any other refuses, so a production-like environment refuses whatever it is named. A service
    /// provider with no <c>IHostEnvironment</c> allows it. Print the refusal and exit
    /// <see cref="HostCommandExitCodes.Usage" /> unless the operator confirmed, as <c>resources purge --force</c> does.
    /// </remarks>
    /// <param name="operation">The operation as the operator typed it, such as <c>'keys retire'</c>.</param>
    /// <param name="remedy">How to run it anyway, such as <c>Pass --force to run it anyway</c>.</param>
    /// <returns>The refusal message, or <see langword="null" />.</returns>
    public string? GetDestructiveRefusal(string operation, string remedy) =>
        DestructiveOperationGuard.Refusal(Services, operation, remedy);
}
