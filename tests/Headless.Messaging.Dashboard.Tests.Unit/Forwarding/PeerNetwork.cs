// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Dashboard;
using Headless.Messaging.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>Routes every forwarded call by its host name to the node registered under it, and records each call.</summary>
internal sealed class PeerNetwork
{
    private readonly ConcurrentDictionary<string, TestServer> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SentCall> _calls = new();

    private readonly ConcurrentDictionary<
        string,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>
    > _answers = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, bool> _hanging = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, TimeSpan> _delays = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentQueue<(Func<SentCall, bool> Match, TaskCompletionSource<SentCall> Signal)> _waiters =
        new();

#pragma warning disable IDE0032 // False positive: Interlocked takes the field by reference, which a property cannot give.
    private int _inFlight;
#pragma warning restore IDE0032

    public IReadOnlyList<SentCall> Calls => [.. _calls];

    /// <summary>Gets how many calls have been sent and not yet answered or failed.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Makes <paramref name="app"/> answer calls to <c>https://{host}</c> and <c>http://{host}</c>.</summary>
    public void Add(string host, WebApplication app) => _nodes[host] = app.GetTestServer();

    /// <summary>Makes calls to <paramref name="host"/> fail as a connection failure would.</summary>
    public void Remove(string host) => _nodes.TryRemove(host, out _);

    /// <summary>Makes calls to <paramref name="host"/> never answer: each ends only when the caller cancels it.</summary>
    public void Hang(string host) => _hanging[host] = true;

    /// <summary>Makes calls to <paramref name="host"/> reach it only after <paramref name="delay"/>, as a slow link would.</summary>
    public void Delay(string host, TimeSpan delay) => _delays[host] = delay;

    /// <summary>
    /// Answers calls to <paramref name="host"/> with what <paramref name="answer"/> returns before the node sees them;
    /// a <see langword="null"/> answer lets the call through. Pass <see langword="null"/> to stop.
    /// </summary>
    public void Answer(string host, Func<HttpRequestMessage, HttpResponseMessage?>? answer)
    {
        if (answer is null)
        {
            _answers.TryRemove(host, out _);
        }
        else
        {
            _answers[host] = (request, _) => Task.FromResult(answer(request));
        }
    }

    /// <summary>
    /// Answers calls to <paramref name="host"/> asynchronously before the node sees them; a <see langword="null"/>
    /// answer lets the call through. Pass <see langword="null"/> to stop.
    /// </summary>
    public void AnswerAsync(
        string host,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? answer
    )
    {
        if (answer is null)
        {
            _answers.TryRemove(host, out _);
        }
        else
        {
            _answers[host] = answer;
        }
    }

    /// <summary>Completes with the next call that <paramref name="match"/> accepts, sent after this call.</summary>
    public Task<SentCall> NextCallAsync(Func<SentCall, bool> match)
    {
        var signal = new TaskCompletionSource<SentCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Enqueue((match, signal));

        return signal.Task;
    }

    /// <summary>A handler that records its calls as sent by <paramref name="caller"/>.</summary>
    public HttpMessageHandler ForCaller(string caller) => new Handler(this, caller);

    public sealed record SentCall(
        string Caller,
        Uri Uri,
        HttpMethod Method,
        bool Signed,
        bool CarriedRawKey,
        string? Access,
        string? Actor,
        string? Payload
    );

    private sealed class Handler(PeerNetwork network, string caller) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref network._inFlight);

            try
            {
                return await _SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref network._inFlight);
            }
        }

        private async Task<HttpResponseMessage> _SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var call = new SentCall(
                caller,
                request.RequestUri!,
                request.Method,
                request.Headers.Contains(ForwardingProtocol.SignatureHeader),
                request.Headers.Contains(ForwardingProtocol.LegacyKeyHeader),
                _Header(request, ForwardingProtocol.AccessHeader),
                _Header(request, ForwardingProtocol.ActorHeader),
                _Header(request, ForwardingProtocol.PayloadHeader)
            );
            network._calls.Enqueue(call);

            foreach (var (match, signal) in network._waiters)
            {
                if (!signal.Task.IsCompleted && match(call))
                {
                    signal.TrySetResult(call);
                }
            }

            if (network._hanging.ContainsKey(request.RequestUri!.Host))
            {
                return await HangingReads
                    .NeverAnswerAsync<HttpResponseMessage>(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (
                network._answers.TryGetValue(request.RequestUri!.Host, out var answer)
                && await answer(request, cancellationToken).ConfigureAwait(false) is { } answered
            )
            {
                return answered;
            }

            if (network._delays.TryGetValue(request.RequestUri!.Host, out var delay))
            {
                // real-wait: the caller's wait for a peer is a real-time I/O timeout, so only real time can outlast it.
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            if (!network._nodes.TryGetValue(request.RequestUri!.Host, out var server))
            {
                throw new HttpRequestException("No node listens at " + request.RequestUri.Host + ".");
            }

            using var invoker = new HttpMessageInvoker(server.CreateHandler(), disposeHandler: true);

            return await invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        private static string? _Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }
}
