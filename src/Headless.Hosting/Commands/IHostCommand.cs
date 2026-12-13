// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>
/// A verb a package adds to <c>RunHeadlessAsync</c>: an operator step that runs against the host's services and
/// configuration without starting the host, such as rotating keys.
/// </summary>
/// <remarks>
/// <para>
/// Register one with <c>AddHostCommand&lt;TCommand&gt;(name)</c>. When the process's first argument equals the name,
/// <c>RunHeadlessAsync</c> runs the startup validation a real start runs, then resolves the command from a new scope
/// and calls <see cref="RunAsync" /> with the remaining arguments instead of running the host.
/// </para>
/// <para>
/// Write the result to <see cref="HostCommandContext.Output" /> and diagnostics to
/// <see cref="HostCommandContext.Error" />. Return 0 on success, 1 on failure, and 2 for invalid arguments, as the
/// built-in verbs do. An exception the command throws is printed as its message and exits 1.
/// </para>
/// </remarks>
[PublicAPI]
public interface IHostCommand
{
    /// <summary>Runs the command.</summary>
    /// <param name="context">The arguments after the verb, the scope's services, and the output streams.</param>
    /// <param name="cancellationToken">Abandons the command.</param>
    /// <returns>The process exit code.</returns>
    Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken);
}

/// <summary>What one <see cref="IHostCommand" /> run receives.</summary>
/// <param name="Arguments">The process arguments after the verb.</param>
/// <param name="Services">The services of the scope the command was resolved from.</param>
/// <param name="Output">Standard output, reserved for the command's result.</param>
/// <param name="Error">Standard error, for diagnostics and usage errors.</param>
[PublicAPI]
public sealed record HostCommandContext(
    IReadOnlyList<string> Arguments,
    IServiceProvider Services,
    TextWriter Output,
    TextWriter Error
);
