// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Bounds the exception text a failed job writes to its rows and its spans. A handler can throw with a message of any
/// size (a whole response body, a serialized payload), and every failed attempt would otherwise copy all of it into the
/// run row, the attempt row, and the trace.
/// </summary>
internal static class JobExceptionText
{
    /// <summary>The most characters a stored failure (JSON or plain reason) may hold.</summary>
    internal const int StoredMaxLength = 4096;

    /// <summary>The most characters one span tag or span status description may hold.</summary>
    internal const int TagMaxLength = 1024;

    /// <summary>Ends text that was cut, so a reader knows the rest existed.</summary>
    internal const string TruncationMarker = "… [truncated]";

    private const string _FramePrefix = "at ";
    private const string _AwaitBoundary = "--- End of stack trace from previous location";
    private const string _RetryPipelinePrefix = "Headless.Jobs.JobsRetryPipeline.";
    private const string _AwaitHelperPrefix = "System.Runtime.CompilerServices.AsyncHelpers.";
    private const string _GeneratedInvokerName = ".InvokeJob_";
    private const string _GeneratedInvokerStateMachine = ".<InvokeJob_";
    private const string _StateMachineStep = ".MoveNext()";

    private const string _GeneratedInvokerParameters =
        "(IServiceProvider serviceProvider, JobContext context, CancellationToken cancellationToken)";

    // Native AOT writes the parameter types without their names.
    private const string _GeneratedInvokerParameterTypes = "(IServiceProvider, JobContext, CancellationToken)";

    // The types that only carry a run to its handler. Listed one by one: a handler may throw from any other
    // Headless.Jobs member, such as JobContext, and that frame is the one a reader needs.
    private static readonly string[] _DispatchPrefixes =
    [
        "Headless.Jobs.JobMiddlewarePipeline.",
        "Headless.Jobs.SetupJobs.",
        "Headless.Jobs.TenantRestoreExecuteMiddleware.",
        "Headless.Jobs.CultureRestoreExecuteMiddleware.",
        "Headless.Jobs.JobsExecutionTaskHandler.",
        "Headless.Jobs.JobsThreadPool.",
        "Headless.Jobs.Testing.Internal.HarnessExecuteMiddleware.",
        "Headless.Jobs.Testing.JobWorkflowTestHarnessBuilder.",
        _RetryPipelinePrefix,
    ];

    /// <summary>
    /// Removes the frames that only dispatch a run from <paramref name="stackTrace"/>, so the bounded space goes to the
    /// application's frames. The text may hold several traces, each under its own exception header line.
    /// </summary>
    /// <remarks>
    /// The first frame of each trace is where it threw, so it always stays, even when the framework is at fault.
    /// </remarks>
    [return: NotNullIfNotNull(nameof(stackTrace))]
    internal static string? StripDispatchFrames(string? stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace))
        {
            return stackTrace;
        }

        var lines = stackTrace.Split('\n');
        var kept = new List<string>(lines.Length);
        string? heldBoundary = null;
        var hasFrame = false;
        var pastRetryPipeline = false;
        var removed = false;

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd('\r');
            var text = line.AsSpan().TrimStart();

            if (text.StartsWith(_AwaitBoundary, StringComparison.Ordinal))
            {
                // Written only once a later frame stays, so a boundary never ends a trace or follows another.
                heldBoundary = hasFrame ? line : null;
                removed = true;
                continue;
            }

            if (!text.StartsWith(_FramePrefix, StringComparison.Ordinal))
            {
                // An exception header or message line: the next frame starts another trace.
                kept.Add(line);
                heldBoundary = null;
                hasFrame = false;
                pastRetryPipeline = false;
                continue;
            }

            var frame = text[_FramePrefix.Length..];

            if (hasFrame)
            {
                // Everything outside the retry pipeline is the worker that called it, including Polly's own frames.
                pastRetryPipeline |= frame.StartsWith(_RetryPipelinePrefix, StringComparison.Ordinal);

                if (pastRetryPipeline || _IsDispatchFrame(frame) || _IsAwaitHelperOfDispatch(frame, lines, index))
                {
                    removed = true;
                    continue;
                }
            }

            if (heldBoundary is not null)
            {
                kept.Add(heldBoundary);
                heldBoundary = null;
            }

            kept.Add(line);
            hasFrame = true;
        }

        return removed ? string.Join(Environment.NewLine, kept) : stackTrace;
    }

    private static bool _IsDispatchFrame(ReadOnlySpan<char> frame)
    {
        foreach (var prefix in _DispatchPrefixes)
        {
            if (frame.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return _IsGeneratedInvokerFrame(frame);
    }

    // The generated invoker lives in the application's module, so it is known by its name and signature. Native AOT
    // does not map an async state machine back to its method, so there a state-machine frame names the state machine.
    private static bool _IsGeneratedInvokerFrame(ReadOnlySpan<char> frame)
    {
        if (
            frame.Contains(_GeneratedInvokerStateMachine, StringComparison.Ordinal)
            && frame.Contains(_StateMachineStep, StringComparison.Ordinal)
        )
        {
            return true;
        }

        return frame.Contains(_GeneratedInvokerName, StringComparison.Ordinal)
            && (
                frame.Contains(_GeneratedInvokerParameters, StringComparison.Ordinal)
                || frame.Contains(_GeneratedInvokerParameterTypes, StringComparison.Ordinal)
            );
    }

    // The runtime adds its own await frame between two async calls; between two dispatch calls it is noise too.
    private static bool _IsAwaitHelperOfDispatch(ReadOnlySpan<char> frame, string[] lines, int index)
    {
        if (!frame.StartsWith(_AwaitHelperPrefix, StringComparison.Ordinal) || index + 1 >= lines.Length)
        {
            return false;
        }

        var next = lines[index + 1].AsSpan().Trim();

        return next.StartsWith(_FramePrefix, StringComparison.Ordinal) && _IsDispatchFrame(next[_FramePrefix.Length..]);
    }

    /// <summary>Returns <paramref name="text"/> cut to <see cref="StoredMaxLength"/>, marked when cut.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    internal static string? ForStore(string? text) => text.TruncateEnd(StoredMaxLength, TruncationMarker);

    /// <summary>Returns <paramref name="text"/> cut to <see cref="TagMaxLength"/>, marked when cut.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    internal static string? ForTag(string? text) => text.TruncateEnd(TagMaxLength, TruncationMarker);
}
