// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using DotNet.Testcontainers.Containers;
using Headless.Checks;

namespace Tests;

/// <summary>
/// Forwards to a real container, but never completes an exec whose command contains one argument, and ignores its
/// cancellation token, as a <c>docker exec</c> does when its output stream stalls on a loaded Docker engine.
/// </summary>
public class StalledExecContainer : DispatchProxy
{
    private IContainer _inner = null!;
    private string _stalledArgument = null!;

    /// <summary>Wraps <paramref name="inner"/>, stalling every exec that passes <paramref name="stalledArgument"/>.</summary>
    public static IContainer Create(IContainer inner, string stalledArgument)
    {
        var container = Create<IContainer, StalledExecContainer>();
        var proxy = (StalledExecContainer)(object)container;
        proxy._inner = inner;
        proxy._stalledArgument = stalledArgument;

        return container;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Argument.IsNotNull(targetMethod);

        if (
            string.Equals(targetMethod.Name, nameof(IContainer.ExecAsync), StringComparison.Ordinal)
            && args is [IList<string> command, ..]
            && command.Contains(_stalledArgument, StringComparer.Ordinal)
        )
        {
            return new TaskCompletionSource<ExecResult>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }
}
