// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Primitives;

namespace Headless.Mediator.Internal;

/// <summary>The instruments of the <see cref="MediatorDiagnostics.MeterName"/> meter.</summary>
/// <remarks>
/// The meter comes from the host's <see cref="IMeterFactory"/>, so each service provider has its own and two hosts in one
/// process never count into each other.
/// </remarks>
internal sealed class MediatorMetrics
{
    internal const string RequestDurationName = "headless.mediator.request.duration";

    internal const string TagRequest = "headless.mediator.request";
    internal const string TagOutcome = "headless.mediator.outcome";
    internal const string TagErrorType = "error.type";

    internal const string OutcomeSuccess = "success";
    internal const string OutcomeFailure = "failure";
    internal const string OutcomeException = "exception";
    internal const string OutcomeCanceled = "canceled";

    // A handler that answers from memory takes less than a millisecond; one that calls a slow service takes seconds.
    private static readonly double[] _RequestDurationBoundaries =
    [
        0.001,
        0.0025,
        0.005,
        0.01,
        0.025,
        0.05,
        0.1,
        0.25,
        0.5,
        1,
        2.5,
        5,
        10,
        30,
    ];

    private readonly Histogram<double> _requestDuration;

    public MediatorMetrics(IMeterFactory meterFactory)
    {
#pragma warning disable CA2000 // The IMeterFactory owns and disposes the meters it creates.
        var meter = meterFactory.Create(MediatorDiagnostics.MeterName);
#pragma warning restore CA2000

        _requestDuration = meter.CreateHistogram(
            RequestDurationName,
            unit: "s",
            description: "Duration of each send: its validators, its behaviors, and its handler.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = _RequestDurationBoundaries }
        );
    }

    /// <summary>Whether a listener takes request durations, so a send can skip reading the clock.</summary>
    public bool RecordsRequestDuration => _requestDuration.Enabled;

    /// <summary>Records a send that returned; <paramref name="error"/> is the failure it returned, if any.</summary>
    public void Returned(string request, Error? error, TimeSpan elapsed)
    {
        if (error is null)
        {
            _Record(request, OutcomeSuccess, elapsed);
        }
        else
        {
            _Record(request, OutcomeFailure, error.Code, elapsed);
        }
    }

    /// <summary>Records a send that threw.</summary>
    public void Threw(string request, Exception exception, bool canceled, TimeSpan elapsed)
    {
        if (canceled)
        {
            _Record(request, OutcomeCanceled, elapsed);
        }
        else
        {
            // A thrown Error is tagged like a returned one, so one error has one series.
            var type = exception is IHasError { Error: var error } ? error.Code : exception.GetType().FullName!;
            _Record(request, OutcomeException, type, elapsed);
        }
    }

    private void _Record(string request, string outcome, TimeSpan elapsed)
    {
        _requestDuration.Record(
            elapsed.TotalSeconds,
            new KeyValuePair<string, object?>(TagRequest, request),
            new KeyValuePair<string, object?>(TagOutcome, outcome)
        );
    }

    private void _Record(string request, string outcome, string errorType, TimeSpan elapsed)
    {
        _requestDuration.Record(
            elapsed.TotalSeconds,
            new KeyValuePair<string, object?>(TagRequest, request),
            new KeyValuePair<string, object?>(TagOutcome, outcome),
            new KeyValuePair<string, object?>(TagErrorType, errorType)
        );
    }
}
