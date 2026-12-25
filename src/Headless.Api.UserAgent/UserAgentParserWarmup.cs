// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Parses one agent after the host starts, because the first parse of a process loads the whole device
/// database and builds the patterns it runs. Without this the first request that reads a device pays for both.
/// </summary>
/// <remarks>
/// It does not gate readiness: a parse that comes first only takes longer. It resolves the parser when it runs, not in
/// the constructor, because an application may have removed it, and a warm-up that cannot be constructed keeps the
/// host unready.
/// </remarks>
internal sealed class UserAgentParserWarmup(IServiceProvider services) : IWarmup
{
    // Matches nothing on purpose: a real browser stops at its first match and leaves the patterns of every other kind of
    // agent unbuilt, while this one runs nearly all of them.
    internal const string Agent = "!!!not-a-user-agent!!!";

    public string Name => "UserAgentParser";

    public bool GatesReadiness => false;

    public Task WarmUpAsync(CancellationToken cancellationToken)
    {
        // A replacement parser, such as a test's substitute, has no database to load and must not see this agent.
        if (services.GetService<IUserAgentParser>() is not UserAgentParser parser)
        {
            return Task.CompletedTask;
        }

        // The host starts its warm-ups one after another on one thread, and a parse is all processor time.
        return Task.Run(() => parser.Parse(Agent), cancellationToken);
    }
}
