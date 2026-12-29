// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Headless.Context;
using Headless.Http;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Idempotency;

/// <summary>
/// HTTP adapter over durable idempotent admission: admits the request's key, runs the handler under the admission's
/// renewed lease, and completes the admission with the captured response (or releases it), so a retry replays the
/// stored response from any node.
/// </summary>
internal sealed partial class IdempotencyMiddleware(
    IOptionsMonitor<HttpIdempotencyOptions> optionsMonitor,
    IIdempotentOperations operations,
    IIdempotencyAdmissionAccessor admissionAccessor,
    ICurrentTenant currentTenant,
    ICurrentUser currentUser,
    IOptions<HttpTenantResolutionOptions> tenancyOptions,
    IProblemDetailsCreator problemDetailsCreator,
    TimeProvider timeProvider,
    ICancellationTokenProvider cancellationTokenProvider,
    ILogger<IdempotencyMiddleware> logger
) : IMiddleware
{
    private static readonly TimeSpan _InitialPollDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _MaxPollDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Processes the incoming request through the idempotency pipeline: key validation, fingerprinting, admission,
    /// in-flight handling, handler execution under a renewed lease, and response capture and completion.
    /// </summary>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="next">The next middleware delegate.</param>
    /// <exception cref="Exception">
    /// Re-throws any exception from the downstream handler after releasing the admission. Release failures are
    /// logged and swallowed so the original exception propagates cleanly. Store failures before the handler runs
    /// propagate when <see cref="HttpIdempotencyOptions.OnStoreError"/> is <see cref="OnStoreErrorBehavior.Throw"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="HttpIdempotencyOptions.RequestFingerprint"/> returns <see langword="null"/> or an empty
    /// array, or <see cref="HttpIdempotencyOptions.TransformReplayedResponse"/> returns an unusable response. Also
    /// propagated from the replay path when the response has already started before it is reached (indicates incorrect
    /// middleware ordering).
    /// </exception>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // An endpoint that opted out runs as if ShouldApply declined it: a key is ignored, and a missing one is not
        // refused.
        if (context.GetEndpoint()?.Metadata.GetMetadata<DisableResponseReplayAttribute>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var ct = cancellationTokenProvider.Token;
        // IOptionsMonitor.CurrentValue is a cached singleton read that still observes reloads, avoiding the
        // per-request options rebuild + FluentValidation pass that IOptionsSnapshot.Value forces per scope.
        var appOptions = optionsMonitor.CurrentValue;

        // Read the idempotency-key header using the app-level HeaderName *before* resolving
        // endpoint metadata. HeaderName overrides via WithIdempotency are deliberately ignored —
        // see EndpointConventionBuilderExtensions remarks.
        var headerValues = context.Request.Headers[appOptions.HeaderName];

        // Absent key → pass-through, unless the endpoint requires one for a request it would handle.
        if (headerValues.Count == 0)
        {
            var keylessOptions = _ResolveOptions(context, appOptions);

            if (
                keylessOptions.KeyRequired
                && keylessOptions.Methods.Contains(context.Request.Method)
                && (keylessOptions.ShouldApply is null || keylessOptions.ShouldApply(context))
            )
            {
                LogKeyRequired();
                await _WriteBadRequestAsync(context, HttpIdempotencyErrors.IdempotencyKeyRequired())
                    .ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
            return;
        }

        // Now resolve per-endpoint options for everything else.
        var options = _ResolveOptions(context, appOptions);

        // Method not opted-in → pass-through
        if (!options.Methods.Contains(context.Request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // ShouldApply override
        if (options.ShouldApply != null && !options.ShouldApply(context))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Reject multi-valued headers before blank checks so a trailing empty header cannot mask an earlier key.
        if (headerValues.Count > 1)
        {
            LogKeyMalformed("multi-valued");
            await _WriteBadRequestAsync(context, HttpIdempotencyErrors.IdempotencyKeyMalformed()).ConfigureAwait(false);
            return;
        }

        var keyHeader = headerValues[0] ?? string.Empty;

        // Validate length and control characters before blank checks so control-character whitespace (such as '\t')
        // is rejected as malformed rather than treated as a missing key.
        if (!IdempotencyRequestScope.IsValidKey(keyHeader, out var malformedReason))
        {
            LogKeyMalformed(malformedReason);
            await _WriteBadRequestAsync(context, HttpIdempotencyErrors.IdempotencyKeyMalformed()).ConfigureAwait(false);
            return;
        }

        // Single space-only or empty header → pass-through, unless the endpoint requires a key.
        if (string.IsNullOrWhiteSpace(keyHeader))
        {
            if (options.KeyRequired)
            {
                LogKeyRequired();
                await _WriteBadRequestAsync(context, HttpIdempotencyErrors.IdempotencyKeyRequired())
                    .ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
            return;
        }

        // Buffer body so it can be read multiple times. The memory-to-disk threshold is independent
        // from the hashing cap, and this still does NOT impose a hard buffer limit — PassThrough
        // mode requires downstream handlers to read bodies that legitimately exceed the cap.
        context.Request.EnableBuffering(options.RequestBodyBufferThreshold);

        var (requestHash, oversize) = await _ComputeRequestHashAsync(context, options, ct).ConfigureAwait(false);

        if (oversize)
        {
            if (options.OversizeBehavior == OversizeBehavior.Reject)
            {
                LogBodyTooLarge(options.MaxBodySizeForHashing);
                var tooLarge = HttpIdempotencyErrors.IdempotencyBodyTooLarge();
                var pd = new ProblemDetails
                {
                    Status = StatusCodes.Status413PayloadTooLarge,
                    Extensions = { ["error"] = tooLarge },
                };
                problemDetailsCreator.Normalize(pd);
                await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            // PassThrough: log and let the request through without idempotency guarantees
            LogBodyCapPassThrough(options.MaxBodySizeForHashing);
            await next(context).ConfigureAwait(false);
            return;
        }

        // Derive the key scope. An empty scope skips idempotency: a KeyDeriver returns one to opt a request out, and
        // without a KeyDeriver, RequireUserIdentity refuses requests that carry no authenticated user rather than
        // let unrelated callers share a key.
        var scope = _BuildScope(context, options, keyHeader);
        if (scope.Length == 0)
        {
            LogSkippedNoIdentity();
            await next(context).ConfigureAwait(false);
            return;
        }

        var request = new AdmissionRequest(
            keyHeader,
            scope,
            HashScope(scope),
            IdempotencyFingerprint.Compute(requestHash!),
            _ResolveStoreTenant()
        );

        IdempotentAdmission admission;
        try
        {
            admission = await _AdmitAsync(request, options, ct).ConfigureAwait(false);
        }
        catch (Exception storeEx) when (_IsStoreFailure(storeEx, ct))
        {
            LogStoreFailure("admit", request.Key, options.OnStoreError.ToString(), storeEx);
            if (options.OnStoreError == OnStoreErrorBehavior.Throw)
            {
                throw;
            }

            await next(context).ConfigureAwait(false);
            return;
        }

        switch (admission.Disposition)
        {
            case IdempotentDisposition.InFlight when options.InFlightStrategy == InFlightStrategy.WaitAndReplay:
                await _WaitAndReplayAsync(context, next, request, admission, options, ct).ConfigureAwait(false);
                return;
            case IdempotentDisposition.InFlight:
                LogInFlightReject(request.Key);
                _SetRetryAfter(context, _ResolveLeaseRemaining(admission));
                var pd = problemDetailsCreator.Conflict(error: HttpIdempotencyErrors.IdempotencyInFlight());
                await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
                return;
            default:
                await _DispatchSettledAsync(context, next, admission, request, options, ct).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// Returns the store key for a scope string: the lowercase SHA-256 hex of its UTF-8 bytes. Always 64 characters,
    /// so a long path or a 255-character header key still fits the store's key limit, and the raw scope (which carries
    /// the user id) never reaches the store or the logs.
    /// </summary>
    internal static string HashScope(string scope)
    {
        return IdempotencyRequestScope.Hash(scope);
    }

    private async ValueTask<IdempotentAdmission> _AdmitAsync(
        AdmissionRequest request,
        HttpIdempotencyOptions options,
        CancellationToken ct
    )
    {
        // The store keys the record by the current tenant, so run the call under the request's store tenant, and
        // hold the scope until the call completes so the handler that follows runs under the ambient tenant again.
        // Release, renewal, and completion key by the admission's recorded tenant and need no scope.
        using (currentTenant.Change(request.TenantId))
        {
            return await operations
                .AdmitAsync(
                    request.Key,
                    request.Fingerprint,
                    IdempotencyResponseSnapshot.Contract,
                    options.InFlightLease,
                    options.Retention,
                    ct
                )
                .ConfigureAwait(false);
        }
    }

    private async ValueTask<IdempotencyPeekStatus> _PeekAsync(AdmissionRequest request, CancellationToken ct)
    {
        using (currentTenant.Change(request.TenantId))
        {
            return await operations.PeekAsync(request.Key, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Routes an admission that is not in flight: run the handler, replay, or report the conflict.</summary>
    private async Task _DispatchSettledAsync(
        HttpContext context,
        RequestDelegate next,
        IdempotentAdmission admission,
        AdmissionRequest request,
        HttpIdempotencyOptions options,
        CancellationToken ct
    )
    {
        switch (admission.Disposition)
        {
            case IdempotentDisposition.Admitted:
                await _ExecuteAndCompleteAsync(context, next, admission, request, options).ConfigureAwait(false);
                return;
            case IdempotentDisposition.Replay:
                await _ReplayAsync(context, admission.Result!, options, request.Key, ct).ConfigureAwait(false);
                return;
            default:
                if (admission.StoredContract is not null)
                {
                    // Same request, but the stored response was written under another snapshot contract (a version
                    // change); it cannot be replayed and must not be re-run, so it is reported like a reused key.
                    LogContractMismatch(request.Key, admission.StoredContract);
                }
                else
                {
                    LogFingerprintMismatch(request.Key);
                }

                await _WriteMismatchAsync(context, options).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// Polls with a doubling, capped backoff until the running attempt settles or the wait budget ends. Each tick
    /// reads the cheap, lock-free <see cref="IIdempotentOperations.PeekAsync" /> instead of the full row-locking
    /// admission; the full admission — the only call that can actually replay a result or take the key over — runs
    /// only when the peek reports the record is no longer <see cref="IdempotencyPeekStatus.Pending" />, or when the
    /// current holder's lease may already have expired, so a stalled attempt is taken over without waiting out the
    /// rest of the poll budget on reads that could only ever confirm the same stale "in flight" status.
    /// </summary>
    private async Task _WaitAndReplayAsync(
        HttpContext context,
        RequestDelegate next,
        AdmissionRequest request,
        IdempotentAdmission admission,
        HttpIdempotencyOptions options,
        CancellationToken ct
    )
    {
        var startedAt = timeProvider.GetTimestamp();
        var delay = _InitialPollDelay;
        var holderLeaseRemaining = _ResolveLeaseRemaining(admission);
        var holderLeaseObservedAt = startedAt;

        while (true)
        {
            var remaining = options.InFlightLockTimeout - timeProvider.GetElapsedTime(startedAt);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await Task.Delay(delay < remaining ? delay : remaining, timeProvider, ct).ConfigureAwait(false);
            delay = delay * 2 < _MaxPollDelay ? delay * 2 : _MaxPollDelay;

            // Once the holder's last-known lease remaining time has elapsed on this host's monotonic clock, a peek can
            // only repeat the stale "in flight" status it read before that instant: skip straight to the full
            // admission, which alone can renew, take over, or replay.
            var leaseMayHaveExpired =
                holderLeaseRemaining is { } leaseRemaining
                && timeProvider.GetElapsedTime(holderLeaseObservedAt) >= leaseRemaining;

            if (!leaseMayHaveExpired)
            {
                IdempotencyPeekStatus peek;

                try
                {
                    peek = await _PeekAsync(request, ct).ConfigureAwait(false);
                }
                catch (Exception storeEx) when (_IsStoreFailure(storeEx, ct))
                {
                    LogStoreFailure("wait-peek", request.Key, options.OnStoreError.ToString(), storeEx);
                    if (options.OnStoreError == OnStoreErrorBehavior.Throw)
                    {
                        throw;
                    }

                    // Another attempt holds the key, so running the handler here could execute the operation twice.
                    // A recoverable 409 lets the client retry once the store is back.
                    break;
                }

                if (peek == IdempotencyPeekStatus.Pending)
                {
                    // Nothing changed since the last admission: another tick of the cheap read is worth far less
                    // than a row-locking write that would only confirm the same disposition.
                    continue;
                }
            }

            IdempotentAdmission reAdmission;

            try
            {
                reAdmission = await _AdmitAsync(request, options, ct).ConfigureAwait(false);
            }
            catch (Exception storeEx) when (_IsStoreFailure(storeEx, ct))
            {
                LogStoreFailure("wait-admit", request.Key, options.OnStoreError.ToString(), storeEx);
                if (options.OnStoreError == OnStoreErrorBehavior.Throw)
                {
                    throw;
                }

                // Another attempt holds the key, so running the handler here could execute the operation twice.
                // A recoverable 409 lets the client retry once the store is back.
                break;
            }

            if (reAdmission.Disposition != IdempotentDisposition.InFlight)
            {
                await _DispatchSettledAsync(context, next, reAdmission, request, options, ct).ConfigureAwait(false);
                return;
            }

            holderLeaseRemaining = _ResolveLeaseRemaining(reAdmission);
            holderLeaseObservedAt = timeProvider.GetTimestamp();
        }

        LogInFlightTimeout(request.Key);
        var retryAfterRemaining = holderLeaseRemaining is { } lastRemaining
            ? lastRemaining - timeProvider.GetElapsedTime(holderLeaseObservedAt)
            : (TimeSpan?)null;
        _SetRetryAfter(context, retryAfterRemaining);
        var pd = problemDetailsCreator.Conflict(error: HttpIdempotencyErrors.IdempotencyInFlightTimeout());
        await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
    }

    private async Task _ExecuteAndCompleteAsync(
        HttpContext context,
        RequestDelegate next,
        IdempotentAdmission admission,
        AdmissionRequest request,
        HttpIdempotencyOptions options
    )
    {
        if (admission.IsTakeover)
        {
            LogTakeover(request.Key);
        }

        // Set synchronously before the handler runs: an HttpContext feature reaches every downstream component,
        // whereas ambient AsyncLocal state set in an async method would not flow back out of it.
        var httpIdempotencyContext = new HttpIdempotencyContext(
            request.HeaderKey,
            request.Scope,
            request.Key,
            admission
        );
        context.Features.Set<IHttpIdempotencyContext>(httpIdempotencyContext);

        var originalBodyFeature = context.Features.Get<IHttpResponseBodyFeature>();
        var originalBody = originalBodyFeature?.Stream ?? context.Response.Body;

        // The middleware owns the capture's rental, not the handler: a handler that disposes Response.Body only ends
        // writing to it, and the bytes it sent are read below before the rental goes back to the pool.
        await using var captureStream = new CaptureStream(
            originalBody,
            options.MaxBodySizeForHashing,
            context.Response.Headers
        );
        CaptureResponseBodyFeature? captureBodyFeature = null;

        try
        {
            if (originalBodyFeature is not null)
            {
                captureBodyFeature = new CaptureResponseBodyFeature(captureStream, originalBodyFeature);
                context.Features.Set<IHttpResponseBodyFeature>(captureBodyFeature);
            }
            else
            {
                context.Response.Body = captureStream;
            }

            using var renewalStop = new CancellationTokenSource();
            var renewal = _RenewWhileRunningAsync(admission, options.InFlightLease, request.Key, renewalStop.Token);

            try
            {
                using var admissionScope = admissionAccessor.Change(admission);
                await next(context).ConfigureAwait(false);
            }
            catch (Exception handlerEx)
            {
                captureBodyFeature?.AbortWriter(handlerEx);
                _RestoreResponseBody(context, originalBodyFeature, originalBody);
                LogHandlerThrew(request.Key, handlerEx);
                await renewalStop.CancelAsync().ConfigureAwait(false);
                await renewal.ConfigureAwait(false);
                await _ReleaseAsync(context, admission, request.Key, options, rethrowOnFailure: false)
                    .ConfigureAwait(false);

                // Only translate a StaleAdmissionException that belongs to THIS request's admission: an inner
                // IIdempotentOperations call on a different key or generation must propagate to the exception handler.
                if (
                    handlerEx is StaleAdmissionException staleEx
                    && staleEx.Key == admission.Key
                    && staleEx.Generation == admission.Generation
                    && !context.Response.HasStarted
                )
                {
                    LogHandlerAdmissionStale(request.Key);
                    context.Response.Clear();
                    var pd = problemDetailsCreator.Conflict(error: HttpIdempotencyErrors.IdempotencyInFlight());
                    await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }

                throw;
            }

            // Flush and complete Response.BodyWriter outside the handler try/catch once next(context) has returned:
            // the handler already succeeded, so a client disconnect or transport flush failure must not release the
            // idempotency key and allow a retry to re-execute the handler.
            Exception? flushException = null;
            if (captureBodyFeature is not null)
            {
                try
                {
                    await captureBodyFeature.CompleteWriterAsync(CancellationToken.None).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Transport flush failure after handler completion is settled below before propagating.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    flushException = ex;
                }
            }

            _RestoreResponseBody(context, originalBodyFeature, originalBody);

            // Both are read before the start below: a wrapping middleware's Response.OnStarting or compressor adds its
            // own Cache-Control and Content-Encoding, which describe neither what the endpoint asked for nor the bytes
            // that were captured.
            var endpointCacheControl = _EndpointCacheControl(context, captureStream);
            var endpointContentEncoding = captureStream.Forwarded
                ? captureStream.ContentEncodingOfCapture
                : context.Response.Headers.ContentEncoding;

            // A success with no body (204, an empty 200) has not started yet, so a cookie that a wrapping middleware
            // adds from Response.OnStarting would be missing when the predicate decides, and the replay would drop it.
            // Other statuses stay unstarted so an outer UseStatusCodePages can still write their body.
            if (
                !context.Response.HasStarted
                && flushException is null
                && !captureStream.TruncatedCapture
                && context.Response.StatusCode is >= 200 and <= 299
            )
            {
                try
                {
                    await _StartResponseAsync(context).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A failed start is settled below like a failed flush, before propagating.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    flushException = ex;
                }
            }

            // Stop renewing before settling, so a renewal cannot race the completion that ends the lease.
            // The loop catches its own failures, so awaiting it only waits for the in-flight renewal to finish.
            await renewalStop.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);

            var cacheable = options.ShouldCacheResponse is { } shouldCacheResponse
                ? shouldCacheResponse(context)
                : DefaultCachePredicate.ShouldCache(context, endpointCacheControl);

            if (cacheable && (captureStream.TruncatedCapture || flushException is not null))
            {
                // The handler succeeded and its side effects stand, but the body could not be captured completely
                // (either too large or the transport threw while flushing buffered BodyWriter bytes). Releasing
                // the key here would let a retry run the handler a second time (a second charge, a second send), so
                // the key settles on a stored 409 that says the request already ran.
                await _CompleteAsync(
                        admission,
                        _UnreplayableResponse(context),
                        request.Key,
                        [],
                        context,
                        options,
                        rethrowOnFailure: flushException is null
                    )
                    .ConfigureAwait(false);

                if (flushException is not null)
                {
                    ExceptionDispatchInfo.Throw(flushException);
                }

                return;
            }

            if (!cacheable)
            {
                await _ReleaseAsync(context, admission, request.Key, options, rethrowOnFailure: flushException is null)
                    .ConfigureAwait(false);

                if (flushException is not null)
                {
                    ExceptionDispatchInfo.Throw(flushException);
                }

                return;
            }

            var capturedHeaders = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Response.Headers)
            {
                if (!options.ReplayHeaderAllowlist.Contains(header.Key))
                {
                    continue;
                }

                var values = header.Value;

                // Store the coding of the captured bytes, not the response's final label: response compression that wraps
                // this middleware labels the shared headers but encodes after the capture, so its Content-Encoding would
                // sit beside plain bytes. Left off, the replay goes through that compressor again, which encodes it for
                // whatever the retry accepts.
                if (
                    string.Equals(
                        header.Key,
                        Microsoft.Net.Http.Headers.HeaderNames.ContentEncoding,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    values = endpointContentEncoding;
                    if (StringValues.IsNullOrEmpty(values))
                    {
                        continue;
                    }
                }

                capturedHeaders[header.Key] = values.ToArray()!;
            }

            // The frame is assembled in a pooled writer and handed over as one exact-size array: CompleteAsync's
            // signature takes memory the callee may read after the call returns, so the capture path pays one copy
            // out of the pool instead of renting memory a deferring store would see zeroed.
            using var frame = new PooledByteBufferWriter(captureStream.CapturedSpan.Length + 256);
            IdempotencyResponseSnapshot.WriteTo(
                frame,
                context.Response.StatusCode,
                capturedHeaders,
                captureStream.CapturedSpan
            );
            var payload = frame.WrittenSpan.ToArray();

            await _CompleteAsync(admission, payload, request.Key, httpIdempotencyContext.Tags, context, options)
                .ConfigureAwait(false);
        }
        finally
        {
            captureBodyFeature?.AbortWriter();
            captureStream.ReturnBuffer();
        }
    }

    private static async Task _StartResponseAsync(HttpContext context)
    {
        // CancellationToken.None: the handler already succeeded, so a client disconnect must not turn its response
        // into an unreplayable one.
        if (context.Response.StatusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent))
        {
            await context.Response.StartAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // Response compression picks its encoder as the response starts, from the Content-Type alone, and later writes
        // that encoder's trailer, which the server rejects on a status that cannot have a body. With nothing accepted,
        // it picks none.
        var acceptEncoding = context.Request.Headers.AcceptEncoding;
        context.Request.Headers.AcceptEncoding = StringValues.Empty;

        try
        {
            await context.Response.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            context.Request.Headers.AcceptEncoding = acceptEncoding;
        }
    }

    private async Task _ReleaseAsync(
        HttpContext context,
        IdempotentAdmission admission,
        string key,
        HttpIdempotencyOptions options,
        bool rethrowOnFailure
    )
    {
        try
        {
            var status = await operations.ReleaseAsync(admission, CancellationToken.None).ConfigureAwait(false);
            if (status != IdempotentLeaseStatus.Released)
            {
                LogReleaseRefused(key, status);
            }
        }
        catch (Exception storeEx)
        {
            LogReleaseFailed(key, storeEx);
            if (rethrowOnFailure && _ShouldRethrowAfterHandler(context, options))
            {
                throw;
            }
        }
    }

    /// <summary>
    /// Whether a store failure after the handler ran should propagate: only while the response has not started and the
    /// options ask for it. Once the response started the client already has it, and throwing would only log a 500 it
    /// never sees.
    /// </summary>
    // Once the response started, its Cache-Control may hold a default that a wrapping middleware added from
    // Response.OnStarting (UseHeadless() adds no-store to every response without one), which would make every response
    // uncacheable. The value the endpoint had set when its first byte left is what the endpoint asked for. Before the
    // response starts, no such callback has run, so the live header is the endpoint's own.
    private static StringValues _EndpointCacheControl(HttpContext context, CaptureStream captureStream)
    {
        return context.Response.HasStarted && captureStream.Forwarded
            ? captureStream.CacheControlOfCapture
            : context.Response.Headers.CacheControl;
    }

    private static bool _ShouldRethrowAfterHandler(HttpContext context, HttpIdempotencyOptions options)
    {
        return !context.Response.HasStarted && options.OnStoreError == OnStoreErrorBehavior.Throw;
    }

    /// <summary>
    /// Renews the admitted lease every third of its duration until stopped or the lease is lost. Each renewal is
    /// bounded by the same interval: a handler that holds its fenced transaction blocks the renewal on the record row,
    /// and an unbounded call would stall the loop until that transaction ends.
    /// </summary>
    private async Task _RenewWhileRunningAsync(
        IdempotentAdmission admission,
        TimeSpan lease,
        string key,
        CancellationToken stopToken
    )
    {
        var interval = lease / 3;

        try
        {
            while (true)
            {
                await Task.Delay(interval, timeProvider, stopToken).ConfigureAwait(false);

                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                Task<IdempotentLeaseRenewal>? renewTask = null;
                IdempotentLeaseRenewal result;

                try
                {
                    // Started inside the try: a store that throws before returning its task is a renewal failure
                    // like any other, not a fault of the loop.
                    renewTask = operations.RenewAsync(admission, lease, callCts.Token).AsTask();
                    result = await renewTask.WaitAsync(interval, timeProvider, stopToken).ConfigureAwait(false);
                }
                catch (TimeoutException) when (renewTask is { IsCompleted: false })
                {
                    // Cancel the abandoned call so it releases its connection, and observe its outcome so a late
                    // failure is not reported as an unobserved task exception.
                    await callCts.CancelAsync().ConfigureAwait(false);
                    renewTask.Forget();
                    LogRenewalTimedOut(key, interval);
                    continue;
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    // Handler finished while a renewal was in flight; cancel and observe any late fault on the
                    // abandoned task so it never surfaces as TaskScheduler.UnobservedTaskException.
                    await callCts.CancelAsync().ConfigureAwait(false);
                    renewTask?.Forget();
                    return;
                }
                catch (Exception renewEx)
                    when (renewEx is not OperationCanceledException || !stopToken.IsCancellationRequested)
                {
                    // Observe renewTask in case WaitAsync timed out right as renewTask faulted before the TimeoutException
                    // filter evaluated.
                    renewTask?.Forget();

                    // The loop never decides the request's outcome: once the handler finished, a renewal that fails
                    // (even one that lost the race with the stop) is only logged, and the completion's fence settles
                    // a lease this attempt no longer holds.
                    LogRenewalFailed(key, renewEx);

                    if (stopToken.IsCancellationRequested)
                    {
                        return;
                    }

                    continue;
                }

                if (!result.IsRenewed)
                {
                    // The lease expired, was taken over, or ended; renewing further cannot win it back, and the
                    // completion's fence will refuse this attempt's result.
                    LogLeaseLost(key, result.Status);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // The handler finished; the loop's job is done.
        }
    }

    private static bool _IsStoreFailure(Exception exception, CancellationToken ct)
    {
        // A cancellation the request itself asked for is not a store failure; let it propagate.
        return exception is not OperationCanceledException || !ct.IsCancellationRequested;
    }

    /// <summary>Stores a settled response for the admission; a store failure after the handler ran is logged, and rethrown only when the options ask for it.</summary>
    private async Task _CompleteAsync(
        IdempotentAdmission admission,
        byte[] payload,
        string idempotencyKey,
        IReadOnlyList<string> tags,
        HttpContext context,
        HttpIdempotencyOptions options,
        bool rethrowOnFailure = true
    )
    {
        try
        {
            // Persist any context-collected tags BEFORE settling the response: if tagging fails, CompleteAsync does
            // not run, so a response containing personal data is never stored as settled without its scrub tags.
            if (tags.Count > 0)
            {
                await operations.AddTagsAsync(admission, tags, CancellationToken.None).ConfigureAwait(false);
            }

            // CancellationToken.None: the handler already ran, so a client disconnect must not strand the admission
            // pending until its lease expires, which would turn every retry into a 409 for that long.
            await operations
                .CompleteAsync(
                    admission,
                    payload,
                    IdempotencyResponseSnapshot.Contract,
                    cancellationToken: CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (StaleAdmissionException staleEx)
        {
            // The lease expired or was taken over while the handler ran; the fence refused this result so only the
            // owning attempt's response is stored. Nothing the client can act on, so it is logged, never thrown.
            LogCompletionRefused(idempotencyKey, staleEx);
        }
        catch (Exception storeEx)
        {
            LogCompletionFailed(idempotencyKey, storeEx);
            if (rethrowOnFailure && _ShouldRethrowAfterHandler(context, options))
            {
                throw;
            }
        }
    }

    /// <summary>
    /// The snapshot a retry replays when the original response could not be captured completely (too large or
    /// interrupted while flushing buffered <see cref="HttpResponse.BodyWriter"/> bytes): a 409 problem response
    /// (<see cref="HttpIdempotencyErrors.Codes.IdempotencyResponseTooLarge"/>), stored under the same contract as any other
    /// response so every store and the replay path handle it unchanged.
    /// </summary>
    private byte[] _UnreplayableResponse(HttpContext context)
    {
        var problem = problemDetailsCreator.Conflict(error: HttpIdempotencyErrors.IdempotencyResponseTooLarge());
        var serializerOptions = context
            .RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
            .Value.SerializerOptions;
        var body = JsonSerializer.SerializeToUtf8Bytes(problem, serializerOptions.GetTypeInfo<ProblemDetails>());
        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Microsoft.Net.Http.Headers.HeaderNames.ContentType] = ["application/problem+json"],
        };

        using var frame = new PooledByteBufferWriter(body.Length + 256);
        IdempotencyResponseSnapshot.WriteTo(frame, StatusCodes.Status409Conflict, headers, body);

        return frame.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Writes the stored response to the current response, replaying status code, allowlisted headers, and body
    /// exactly as originally captured unless <see cref="HttpIdempotencyOptions.TransformReplayedResponse"/> changes them.
    /// Sets the <c>Idempotent-Replayed: true</c> response header.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The response has already started. Indicates <c>UseHeadlessHttpIdempotency()</c> is ordered after
    /// middleware that already wrote to the response body.
    /// </exception>
    private async Task _ReplayAsync(
        HttpContext context,
        IdempotentResult result,
        HttpIdempotencyOptions options,
        string key,
        CancellationToken ct
    )
    {
        await IdempotencyRequestScope.ReplayAsync(context, result, options, ct).ConfigureAwait(false);

        LogReplayHit(key);
    }

    private async Task _WriteMismatchAsync(HttpContext context, HttpIdempotencyOptions options)
    {
        var reused = HttpIdempotencyErrors.IdempotencyKeyReused();

        var pd =
            options.MismatchStatusCode == StatusCodes.Status409Conflict
                ? problemDetailsCreator.Conflict(error: reused)
                : problemDetailsCreator.UnprocessableEntity(
                    new Dictionary<string, IReadOnlyList<ValidationError>>(StringComparer.Ordinal)
                    {
                        ["idempotency_key"] = [new ValidationError(reused.Code, reused.Message)],
                    }
                );

        await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
    }

    private async Task _WriteBadRequestAsync(HttpContext context, InvalidRequestError error)
    {
        var pd = problemDetailsCreator.BadRequest(error: error);
        await Results.Problem(pd).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static void _RestoreResponseBody(
        HttpContext context,
        IHttpResponseBodyFeature? originalBodyFeature,
        Stream originalBody
    )
    {
        if (originalBodyFeature is not null)
        {
            context.Features.Set(originalBodyFeature);
        }
        else
        {
            context.Response.Body = originalBody;
        }
    }

    /// <summary>
    /// Computes how much of the holder's lease remained when <paramref name="admission" /> was observed, using the
    /// store's own <see cref="IdempotentAdmission.ObservedAt" /> clock when available so host-vs-database clock skew
    /// neither inflates <c>Retry-After</c> nor collapses it to 1 second. Falls back to the host clock only for stores
    /// or test stubs that do not report <c>ObservedAt</c>.
    /// </summary>
    private TimeSpan? _ResolveLeaseRemaining(IdempotentAdmission admission)
    {
        if (admission.LeaseExpiresAt is not { } expiresAt)
        {
            return null;
        }

        return expiresAt - (admission.ObservedAt ?? timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Tells a client refused because another attempt holds the key when that attempt's lease runs out, the earliest
    /// moment a retry can be admitted (as a takeover) instead of refused again. Omitted when the holder's lease is
    /// unknown.
    /// </summary>
    private static void _SetRetryAfter(HttpContext context, TimeSpan? holderLeaseRemaining)
    {
        if (holderLeaseRemaining is { } remaining)
        {
            context.Response.Headers.RetryAfter = RetryAfterSeconds
                .From(remaining)
                .ToString(CultureInfo.InvariantCulture);
        }
    }

    private static HttpIdempotencyOptions _ResolveOptions(HttpContext context, HttpIdempotencyOptions appOptions)
    {
        var metadata = context.GetEndpoint()?.Metadata;

        // Clone + merge per request. A static cache keyed by metadata captured `appOptions` from
        // the first observation, which silently ignored subsequent IOptionsMonitor reloads for
        // endpoints with WithIdempotency(...) while plain endpoints honored reloads — an
        // asymmetric drift that was very hard to debug. Cloning per request costs a struct copy
        // plus two HashSet allocations (Methods, ReplayHeaderAllowlist), well below request-flow
        // noise.
        return metadata is null ? appOptions : appOptions.WithEndpointMetadata(metadata);
    }

    /// <summary>Returns the tenant the store keys this request's record under; see <see cref="IdempotencyRequestScope.StoreTenant" />.</summary>
    private string? _ResolveStoreTenant()
    {
        return IdempotencyRequestScope.StoreTenant(currentUser, tenancyOptions.Value);
    }

    private string _BuildScope(HttpContext context, HttpIdempotencyOptions options, string keyHeader)
    {
        return IdempotencyRequestScope.Build(
            context,
            options,
            currentUser,
            context.Request.Method,
            context.Request.Path.Value ?? "",
            context.Request.QueryString.Value ?? string.Empty,
            keyHeader
        );
    }

    /// <summary>
    /// Wraps <see cref="StreamResponseBodyFeature"/> around <see cref="CaptureStream"/> so bytes buffered in
    /// <see cref="HttpResponse.BodyWriter"/> can be flushed into the capture stream before the original body feature
    /// is restored, without allocating a <see cref="PipeWriter"/> when the handler never touches <c>BodyWriter</c>.
    /// </summary>
    private sealed class CaptureResponseBodyFeature(CaptureStream stream, IHttpResponseBodyFeature priorFeature)
        : IHttpResponseBodyFeature
    {
        private static readonly InvalidOperationException _AbortedException = new("Response body capture aborted.");
        private readonly CaptureStream _captureStream = stream;
        private readonly StreamResponseBodyFeature _inner = new(stream, priorFeature);
        private BodyWriterFlushingStream? _exposedStream;
        private bool _writerAccessed;
        private bool _writerFinalized;

        public Stream Stream => _exposedStream ??= new BodyWriterFlushingStream(_captureStream, this);

        public PipeWriter Writer
        {
            get
            {
                _writerAccessed = true;
                return _inner.Writer;
            }
        }

        private bool _HasUnflushedWriterBytes() =>
            _writerAccessed && !_writerFinalized && _inner.Writer.UnflushedBytes > 0;

        public void DisableBuffering() => _inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            if (!_HasUnflushedWriterBytes())
            {
                return _inner.SendFileAsync(path, offset, count, cancellationToken);
            }

            return _FlushWriterThenSendFileAsync(path, offset, count, cancellationToken);
        }

        public Task CompleteAsync() => _inner.CompleteAsync();

        public async ValueTask CompleteWriterAsync(CancellationToken cancellationToken)
        {
            if (_writerFinalized)
            {
                return;
            }

            _writerFinalized = true;

            if (!_writerAccessed)
            {
                _inner.Dispose();
                return;
            }

            try
            {
                await _inner.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                await _inner.Writer.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Discard any remaining buffered bytes while returning rented ArrayPool segments and disposing the CTS.
                await _inner.Writer.CompleteAsync(ex).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _inner.Dispose();
            }
        }

        public void AbortWriter(Exception? exception = null)
        {
            if (_writerFinalized)
            {
                return;
            }

            _writerFinalized = true;

            if (_writerAccessed)
            {
                // Passing a non-null exception causes StreamPipeWriter to discard unflushed bytes without touching the
                // underlying stream while returning rented ArrayPool segments and disposing its internal CTS.
                _inner.Writer.Complete(exception ?? _AbortedException);
            }

            _inner.Dispose();
        }

        private async Task _FlushWriterThenSendFileAsync(
            string path,
            long offset,
            long? count,
            CancellationToken cancellationToken
        )
        {
            await _inner.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            await _inner.SendFileAsync(path, offset, count, cancellationToken).ConfigureAwait(false);
        }

        private ValueTask<FlushResult> _FlushWriterAsync(CancellationToken cancellationToken)
        {
            return _inner.Writer.FlushAsync(cancellationToken);
        }

        private void _FlushWriterSync()
        {
            // PipeWriter exposes only FlushAsync; synchronous Response.Body writes or flushes must drain buffered
            // BodyWriter bytes into CaptureStream first so response bytes stay in order.
            _inner.Writer.FlushAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        private sealed class BodyWriterFlushingStream(CaptureStream inner, CaptureResponseBodyFeature owner) : Stream
        {
#pragma warning disable CA2213 // inner is owned and disposed by IdempotencyMiddleware
            private readonly CaptureStream _inner = inner;
#pragma warning restore CA2213

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (owner._HasUnflushedWriterBytes())
                {
                    owner._FlushWriterSync();
                }

                _inner.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (owner._HasUnflushedWriterBytes())
                {
                    owner._FlushWriterSync();
                }

                _inner.Write(buffer);
            }

            public override void WriteByte(byte value)
            {
                if (owner._HasUnflushedWriterBytes())
                {
                    owner._FlushWriterSync();
                }

                _inner.WriteByte(value);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (!owner._HasUnflushedWriterBytes())
                {
#pragma warning disable CA1835 // Forwarding the byte[] WriteAsync overload directly avoids a ValueTask.AsTask allocation on the fast path.
                    return _inner.WriteAsync(buffer, offset, count, cancellationToken);
#pragma warning restore CA1835
                }

                return _FlushThenWriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            }

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default
            )
            {
                if (!owner._HasUnflushedWriterBytes())
                {
                    return _inner.WriteAsync(buffer, cancellationToken);
                }

                return _FlushThenWriteAsync(buffer, cancellationToken);
            }

            public override void Flush()
            {
                if (owner._HasUnflushedWriterBytes())
                {
                    owner._FlushWriterSync();
                }

                _inner.Flush();
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                if (!owner._HasUnflushedWriterBytes())
                {
                    return _inner.FlushAsync(cancellationToken);
                }

                return _FlushThenFlushAsync(cancellationToken);
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

            public override void SetLength(long value) => _inner.SetLength(value);

            public override ValueTask DisposeAsync()
            {
                if (!owner._HasUnflushedWriterBytes())
                {
                    return base.DisposeAsync();
                }

                return _FlushThenDisposeAsync();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (owner._HasUnflushedWriterBytes())
                    {
                        owner._FlushWriterSync();
                    }

                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }

            private async ValueTask _FlushThenWriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken
            )
            {
                await owner._FlushWriterAsync(cancellationToken).ConfigureAwait(false);
                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            private async Task _FlushThenFlushAsync(CancellationToken cancellationToken)
            {
                await owner._FlushWriterAsync(cancellationToken).ConfigureAwait(false);
                await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            private async ValueTask _FlushThenDisposeAsync()
            {
                await owner._FlushWriterAsync(CancellationToken.None).ConfigureAwait(false);
                await base.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Walks the buffered body to enforce the hashing cap and returns the bytes the fingerprint is computed over:
    /// SHA-256 of the body, or the custom <see cref="HttpIdempotencyOptions.RequestFingerprint"/> output.
    /// </summary>
    private static async ValueTask<(byte[]? Hash, bool Oversize)> _ComputeRequestHashAsync(
        HttpContext context,
        HttpIdempotencyOptions options,
        CancellationToken ct
    )
    {
        var requestBody = context.Request.Body;
        var cap = options.MaxBodySizeForHashing;
        var useCustomFingerprint = options.RequestFingerprint != null;
        var buffer = ArrayPool<byte>.Shared.Rent(4096);

        try
        {
            // When a custom fingerprint delegate is configured we still walk the body to enforce
            // the cap (oversize PassThrough/Reject), but we skip the SHA-256 hashing work since
            // the delegate is the source of truth.
            using var hash = useCustomFingerprint ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var totalRead = 0;

            while (totalRead <= cap)
            {
                var toRead = Math.Min(buffer.Length, cap + 1 - totalRead);
                var read = await requestBody.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                totalRead += read;

                if (totalRead > cap)
                {
                    requestBody.Position = 0;
                    return (null, true);
                }

                hash?.AppendData(buffer, 0, read);
            }

            requestBody.Position = 0;

            if (useCustomFingerprint)
            {
                var customFingerprint = await options.RequestFingerprint!(context).ConfigureAwait(false);
                // Rewind unconditionally — the delegate may have consumed the body
                requestBody.Position = 0;

                // A delegate that returns null/empty would collapse every distinct request body
                // onto a single fingerprint, letting any two requests cross-replay. Treat that as
                // a programming error.
                if (customFingerprint is null || customFingerprint.Length == 0)
                {
                    throw new InvalidOperationException(
                        "HttpIdempotencyOptions.RequestFingerprint returned null or an empty byte[]; "
                            + "the delegate must produce a non-empty hash of the request payload."
                    );
                }

                return (customFingerprint, false);
            }

            return (hash!.GetCurrentHash(), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The per-request identity of an admission: header value, scope, store key, fingerprint, and the tenant the store
    /// keys the record under.
    /// </summary>
    private sealed record AdmissionRequest(
        string HeaderKey,
        string Scope,
        string Key,
        IdempotencyFingerprint Fingerprint,
        string? TenantId
    );

    [LoggerMessage(Level = LogLevel.Information, Message = "Idempotency replay hit for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogReplayHit(string idempotencyKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency fingerprint mismatch for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogFingerprintMismatch(string idempotencyKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency response for key {IdempotencyKey} is stored under contract {StoredContract} and cannot be replayed"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogContractMismatch(string idempotencyKey, string storedContract);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency in-flight reject for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogInFlightReject(string idempotencyKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency in-flight timeout for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogInFlightTimeout(string idempotencyKey);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Idempotency key {IdempotencyKey} taken over from an attempt that ended without completing"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogTakeover(string idempotencyKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency request body exceeded cap {Cap}; rejecting with 413"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogBodyTooLarge(int cap);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency request body exceeded cap {Cap}; passing through without idempotency guarantees"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogBodyCapPassThrough(int cap);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency-Key header missing on an endpoint that requires it"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogKeyRequired();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency-Key header rejected: {Reason}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogKeyMalformed(string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency skipped: RequireUserIdentity is set, no authenticated user is present, and no KeyDeriver is configured"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogSkippedNoIdentity();

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency store call failed at {Site} for key {IdempotencyKey}; behavior={Behavior}"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogStoreFailure(string site, string idempotencyKey, string behavior, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency completion refused for key {IdempotencyKey}: the attempt no longer owns the key"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogCompletionRefused(string idempotencyKey, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Idempotency completion failed for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogCompletionFailed(string idempotencyKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency release refused for key {IdempotencyKey} with status {Status}"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogReleaseRefused(string idempotencyKey, IdempotentLeaseStatus status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency release failed for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogReleaseFailed(string idempotencyKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency lease renewal for key {IdempotencyKey} did not finish within {Timeout}; retrying on the next tick"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogRenewalTimedOut(string idempotencyKey, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency lease renewal failed for key {IdempotencyKey}")]
    // ReSharper disable once InconsistentNaming
    private partial void LogRenewalFailed(string idempotencyKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency lease for key {IdempotencyKey} lost ({Status}); renewal stopped"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogLeaseLost(string idempotencyKey, IdempotentLeaseStatus status);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Idempotency handler threw for key {IdempotencyKey}; releasing the admission before propagating"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogHandlerThrew(string idempotencyKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency handler for key {IdempotencyKey} lost its admission to another attempt; answered 409"
    )]
    // ReSharper disable once InconsistentNaming
    private partial void LogHandlerAdmissionStale(string idempotencyKey);
}
