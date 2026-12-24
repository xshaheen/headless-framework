// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging.Internal;

/// <summary>The observers a host registered, resolved once before or on the first write that reports to them.</summary>
internal sealed class MessageStateObservers
{
    private readonly IServiceProvider _services;
    private readonly Lock _gate = new();
    private IMessageStateObserver[]? _observers;

    public MessageStateObservers(IServiceProvider services)
    {
        Argument.IsNotNull(services);
        _services = services;
    }

    /// <summary>
    /// Resolves the registered observers while the host's service provider is still live, so a message write finishing
    /// during shutdown still reaches every observer without touching a disposing container.
    /// </summary>
    public void WarmUp()
    {
        _ = _Resolve();
    }

    /// <summary>Tells every observer that <paramref name="message"/>'s state write landed and committed.</summary>
    public void Notify(
        MessageType messageType,
        MediumMessage message,
        StatusName? status = null,
        bool isTerminal = false
    )
    {
        foreach (var observer in _Resolve())
        {
            observer.OnStateWritten(messageType, message, status, isTerminal);
        }
    }

    private IMessageStateObserver[] _Resolve()
    {
        if (Volatile.Read(ref _observers) is { } cached)
        {
            return cached;
        }

        lock (_gate)
        {
            if (_observers is { } alreadyResolved)
            {
                return alreadyResolved;
            }

            // Resolved lazily because the pipelines are built while the container is still resolving the host's
            // services. If the first notification arrives only after the container has begun disposing (e.g., an
            // in-flight write finishing during host teardown), return an empty list instead of failing the write.
            IMessageStateObserver[] resolved;

            try
            {
                resolved = [.. _services.GetServices<IMessageStateObserver>()];
            }
            catch (ObjectDisposedException)
            {
                resolved = [];
            }

            Volatile.Write(ref _observers, resolved);
            return resolved;
        }
    }
}
