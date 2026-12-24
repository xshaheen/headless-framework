// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Messaging.Nats;

/// <summary>The errors a check raises for JetStream objects the deploy step owns, each naming the fix.</summary>
internal static class NatsTopologyErrors
{
    /// <summary>The fix every missing or stale shared object names.</summary>
    public const string Remedy =
        "Run 'resources provision' (dotnet <app>.dll resources provision) in the deployment, or call "
        + "AddDeployStepsOnStartup() in development.";

    /// <summary>Returns the error for a JetStream <paramref name="kind"/> named <paramref name="name"/> that does not exist.</summary>
    public static ResourceProvisioningException Missing(string kind, string name, Exception? innerException = null) =>
        new($"NATS JetStream {kind} '{name}' does not exist. {Remedy}", innerException);
}
