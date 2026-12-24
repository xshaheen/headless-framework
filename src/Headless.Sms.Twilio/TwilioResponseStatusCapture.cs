// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Sms.Twilio;

/// <summary>
/// Carries the HTTP status code of Twilio's response from the HTTP handler back to <see cref="TwilioSmsSender"/>.
/// </summary>
/// <remarks>
/// When an upstream proxy or Twilio edge returns a non-JSON error body (such as an HTML 502 page), the Twilio SDK
/// throws an exception with <c>Status == 0</c> and the raw response body as its message. Capturing the HTTP status
/// in a <see cref="DelegatingHandler"/> lets the sender classify the failure accurately without parsing or exposing
/// the response body. Each send opens its own ambient slot, so concurrent sends over one shared
/// client never overwrite each other's status.
/// </remarks>
internal sealed class TwilioResponseStatusCapture
{
    private readonly AmbientValue<Slot> _current = new();

    /// <summary>Opens a capture slot for the current async flow.</summary>
    [MustDisposeResource]
    public Slot Begin()
    {
        var slot = new Slot();
        slot.Frame = _current.Push(slot);

        return slot;
    }

    public void Record(int status)
    {
        if (_current.Current is { } slot)
        {
            slot.Status = status;
        }
    }

    internal sealed class Slot : IDisposable
    {
        /// <summary>The response HTTP status code, or <c>0</c> when no response arrived.</summary>
        public int Status { get; set; }

        internal IDisposable? Frame { get; set; }

        public void Dispose() => Frame?.Dispose();
    }
}

/// <summary>Records each Twilio HTTP response status into the active <see cref="TwilioResponseStatusCapture"/> slot.</summary>
internal sealed class TwilioResponseStatusHandler(TwilioResponseStatusCapture capture) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        capture.Record((int)response.StatusCode);

        return response;
    }
}
