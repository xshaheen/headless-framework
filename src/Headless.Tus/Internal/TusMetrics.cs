// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.Tus.Internal;

/// <summary>
/// The instruments of the <see cref="TusDiagnostics.MeterName"/> meter. Each method returns at once when nothing
/// listens to its instrument, so an unobserved endpoint builds no tags.
/// </summary>
/// <remarks>
/// The meter comes from the host's <see cref="IMeterFactory"/>, so each service provider has its own and two hosts in
/// one process never count into each other.
/// </remarks>
internal sealed class TusMetrics
{
    internal const string UploadsCreatedName = "headless.tus.uploads.created";
    internal const string UploadsFinishedName = "headless.tus.uploads.finished";
    internal const string UploadsRefusedName = "headless.tus.uploads.refused";
    internal const string UploadsRemovedName = "headless.tus.uploads.removed";
    internal const string BytesReceivedName = "headless.tus.bytes.received";
    internal const string RequestDurationName = "headless.tus.request.duration";
    internal const string CleanupDurationName = "headless.tus.cleanup.duration";

    internal const string TagEndpoint = "headless.tus.endpoint";
    internal const string TagStage = "headless.tus.refusal.stage";
    internal const string TagReason = "headless.tus.removal.reason";
    internal const string TagResult = "headless.tus.cleanup.result";
    internal const string TagMethod = "http.request.method";
    internal const string TagStatusCode = "http.response.status_code";

    /// <summary>The endpoint tag of the endpoint declared without a name.</summary>
    internal const string DefaultEndpointTag = "default";

    /// <summary>The removal reason of everything an expired-uploads cleanup pass removes.</summary>
    internal const string ReasonExpired = "expired";

    internal const string StageCreate = "create";
    internal const string StageWrite = "write";

    /// <summary>A creating request the store refused because the volume has no room for it.</summary>
    internal const string StageCapacity = "capacity";

    internal const string ResultSuccess = "success";
    internal const string ResultFailure = "failure";

    // A status request or a small chunk takes milliseconds; a large chunk over a slow link takes minutes.
    private static readonly double[] _RequestDurationBoundaries =
    [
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
        60,
        120,
        300,
    ];

    // A pass over a few uploads takes milliseconds; one over many, with observers, can take minutes.
    private static readonly double[] _CleanupDurationBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 30, 60, 300];

    private readonly Counter<long> _created;
    private readonly Counter<long> _finished;
    private readonly Counter<long> _refused;
    private readonly Counter<long> _removed;
    private readonly Counter<long> _bytesReceived;
    private readonly Histogram<double> _requestDuration;
    private readonly Histogram<double> _cleanupDuration;

    public TusMetrics(IMeterFactory meterFactory)
    {
#pragma warning disable CA2000 // The IMeterFactory owns and disposes the meters it creates.
        var meter = meterFactory.Create(TusDiagnostics.MeterName);
#pragma warning restore CA2000

        _created = meter.CreateCounter<long>(
            UploadsCreatedName,
            unit: "{upload}",
            description: "Uploads the endpoint created."
        );

        _finished = meter.CreateCounter<long>(
            UploadsFinishedName,
            unit: "{upload}",
            description: "Uploads whose last byte the endpoint stored."
        );

        _refused = meter.CreateCounter<long>(
            UploadsRefusedName,
            unit: "{request}",
            description: "Creating or writing requests refused by the endpoint's upload rules or an application "
                + "validator: a declared type, extension, metadata, or length it does not allow, first bytes that do "
                + "not match, or a store with no room left for the upload."
        );

        _removed = meter.CreateCounter<long>(
            UploadsRemovedName,
            unit: "{upload}",
            description: "Uploads removed from the store by their client, by the endpoint after refusing their "
                + "content, or by the expired-uploads cleanup."
        );

        _bytesReceived = meter.CreateCounter<long>(
            BytesReceivedName,
            unit: "By",
            description: "Upload bytes the endpoint stored."
        );

        _requestDuration = meter.CreateHistogram(
            RequestDurationName,
            unit: "s",
            description: "Duration of each request to an upload endpoint.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = _RequestDurationBoundaries }
        );

        _cleanupDuration = meter.CreateHistogram(
            CleanupDurationName,
            unit: "s",
            description: "Duration of each expired-uploads cleanup pass this node ran.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = _CleanupDurationBoundaries }
        );
    }

    public void UploadCreated(string endpoint)
    {
        if (_created.Enabled)
        {
            _created.Add(1, new KeyValuePair<string, object?>(TagEndpoint, _EndpointTag(endpoint)));
        }
    }

    public void UploadFinished(string endpoint)
    {
        if (_finished.Enabled)
        {
            _finished.Add(1, new KeyValuePair<string, object?>(TagEndpoint, _EndpointTag(endpoint)));
        }
    }

    public void UploadRefused(string endpoint, string stage)
    {
        if (_refused.Enabled)
        {
            _refused.Add(
                1,
                new KeyValuePair<string, object?>(TagEndpoint, _EndpointTag(endpoint)),
                new KeyValuePair<string, object?>(TagStage, stage)
            );
        }
    }

    public void UploadsRemoved(TusUploadRemovalReason reason, int count = 1)
    {
        UploadsRemoved(_ReasonTag(reason), count);
    }

    public void UploadsRemoved(string reason, int count)
    {
        if (count > 0 && _removed.Enabled)
        {
            _removed.Add(count, new KeyValuePair<string, object?>(TagReason, reason));
        }
    }

    public void BytesReceived(string endpoint, long bytes)
    {
        if (bytes > 0 && _bytesReceived.Enabled)
        {
            _bytesReceived.Add(bytes, new KeyValuePair<string, object?>(TagEndpoint, _EndpointTag(endpoint)));
        }
    }

    /// <summary>Whether a listener takes request durations, so a caller can skip reading the clock.</summary>
    public bool RecordsRequestDuration => _requestDuration.Enabled;

    public void RequestCompleted(string endpoint, string method, int statusCode, TimeSpan elapsed)
    {
        if (!_requestDuration.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { TagEndpoint, _EndpointTag(endpoint) },
            { TagMethod, _MethodTag(method) },
            { TagStatusCode, statusCode },
        };

        _requestDuration.Record(elapsed.TotalSeconds, tags);
    }

    public void CleanupPassCompleted(bool succeeded, TimeSpan elapsed)
    {
        if (_cleanupDuration.Enabled)
        {
            _cleanupDuration.Record(
                elapsed.TotalSeconds,
                new KeyValuePair<string, object?>(TagResult, succeeded ? ResultSuccess : ResultFailure)
            );
        }
    }

    private static string _EndpointTag(string endpoint)
    {
        return endpoint.Length == 0 ? DefaultEndpointTag : endpoint;
    }

    private static string _ReasonTag(TusUploadRemovalReason reason)
    {
        return reason switch
        {
            TusUploadRemovalReason.ClientDeleted => "client_deleted",
            TusUploadRemovalReason.Refused => "refused",
            TusUploadRemovalReason.Expired => ReasonExpired,
            TusUploadRemovalReason.RetentionExpired => ReasonExpired,
            _ => "other",
        };
    }

    // The method comes from the client, so anything a tus endpoint does not serve is folded into one value.
    private static string _MethodTag(string method)
    {
        return method switch
        {
            "POST" => "POST",
            "PATCH" => "PATCH",
            "HEAD" => "HEAD",
            "DELETE" => "DELETE",
            "OPTIONS" => "OPTIONS",
            "GET" => "GET",
            _ => "_OTHER",
        };
    }
}
