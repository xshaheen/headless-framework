// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.Hosting;

/// <summary>The <c>describe</c> verb of <c>RunHeadlessAsync</c>: prints the host manifest as JSON.</summary>
internal sealed class DescribeCommand : IHostCommand
{
    public static HostCommandSyntax Syntax { get; } = new("describe", "Usage: describe");

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        // Buffered, so a manifest that fails halfway leaves standard output empty instead of holding half a document.
#pragma warning disable RCS1261 // Fix makes the code worse: a MemoryStream releases nothing asynchronously, and await using would bring back the ConfigureAwait ceremony.
        using var buffer = new MemoryStream();
#pragma warning restore RCS1261
        await HostManifest.WriteAsync(context.Services, buffer, cancellationToken).ConfigureAwait(false);
        var manifest = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);

        await context.WriteOutputAsync(manifest + "\n", cancellationToken).ConfigureAwait(false);

        return HostCommandExitCodes.Success;
    }
}
