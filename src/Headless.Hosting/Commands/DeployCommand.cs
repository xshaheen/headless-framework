// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>The <c>deploy</c> verb of <c>RunHeadlessAsync</c>: <c>resources provision</c>, then <c>seed</c>.</summary>
internal sealed class DeployCommand : IHostCommand
{
    public static HostCommandSyntax Syntax { get; } = new("deploy", "Usage: deploy");

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
    {
        // The runner validated the host once, for both steps.
        var provisioned = await new ResourcesCommand()
            .RunAsync(_Context<ResourcesCommand>(context, "provision"), cancellationToken)
            .ConfigureAwait(false);

        if (provisioned != HostCommandExitCodes.Success)
        {
            return provisioned;
        }

        return await new SeedCommand()
            .RunAsync(_Context<SeedCommand>(context), cancellationToken)
            .ConfigureAwait(false);
    }

    private static HostCommandContext _Context<TCommand>(HostCommandContext context, params string[] args)
        where TCommand : IHostCommand
    {
        if (!TCommand.Syntax.TryParse(args, out var arguments, out var error))
        {
            throw new InvalidOperationException(error);
        }

        return new HostCommandContext(arguments, context.Services, context.Output, context.Error);
    }
}
