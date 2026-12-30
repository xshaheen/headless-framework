// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable CA1050, MA0047 // The runtime finds a startup hook by the type name StartupHook in no namespace.
internal static class StartupHook
#pragma warning restore CA1050, MA0047
{
    /// <summary>
    /// Runs before the test runner's entry point in a child started with this assembly in DOTNET_STARTUP_HOOKS, which
    /// lets the test assembly double as the second worker process without an entry point of its own.
    /// </summary>
    public static void Initialize() => Tests.CancellationWorker.RunIfRequested();
}
