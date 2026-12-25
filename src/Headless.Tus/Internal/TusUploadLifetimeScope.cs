// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Tus.Internal;

/// <summary>
/// Tells an upload store how long the endpoint serving the current request keeps an upload, so the store can write
/// an upload's expiry and removal deadline together with the state they belong to. A process that stops between two
/// writes then never leaves an upload no cleanup pass removes.
/// </summary>
/// <remarks>
/// A call nobody bound, such as a request served by tusdotnet's own <c>MapTus</c> or an application's own use of the
/// store, has no lifetime: the store then writes only what it is told to.
/// </remarks>
internal sealed class TusUploadLifetimeScope
{
    private readonly AmbientValue<TusUploadLifetime> _bound = new();

    /// <summary>The lifetime the current call was bound to, or <see langword="null"/> when nobody bound one.</summary>
    public TusUploadLifetime? Current => _bound.Current;

    /// <summary>
    /// Makes <paramref name="lifetime"/> the current one for the store calls of this asynchronous flow, until the
    /// returned handle is disposed.
    /// </summary>
    /// <remarks>
    /// Call it in the method that awaits the store calls: a value set inside an awaited method does not flow back to
    /// its caller.
    /// </remarks>
    public IDisposable Bind(TusUploadLifetime lifetime)
    {
        return _bound.Push(lifetime);
    }
}

/// <summary>How long one request's endpoint keeps an upload, and whether the store already recorded it.</summary>
/// <param name="expiration">How long an unfinished upload stays after its creation or its last write.</param>
/// <param name="finishedUploadRetention">
/// How long a finished upload stays, or <see langword="null"/> when nothing removes it.
/// </param>
internal sealed class TusUploadLifetime(TimeSpan expiration, TimeSpan? finishedUploadRetention)
{
    public TimeSpan Expiration { get; } = expiration;

    public TimeSpan? FinishedUploadRetention { get; } = finishedUploadRetention;

    /// <summary>
    /// Set by a store that wrote the exact removal deadline in the write that finished the upload, so the upload
    /// layer does not write it a second time.
    /// </summary>
    public bool IsDeadlineRecorded { get; set; }

    /// <summary>
    /// The instant <paramref name="duration"/> after <paramref name="start"/>. An endpoint's durations have no upper
    /// bound, so one past the calendar's end stops there instead of failing the write that carries it.
    /// </summary>
    public static DateTimeOffset After(DateTimeOffset start, TimeSpan duration)
    {
        return duration < DateTimeOffset.MaxValue - start ? start + duration : DateTimeOffset.MaxValue;
    }
}
