// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Stands in for, or observes, one message listing; <paramref name="next"/> reads the real storage.</summary>
internal delegate ValueTask<MessageListPage> MessageListInterceptor(
    MessageListQuery query,
    CancellationToken cancellationToken,
    Func<ValueTask<MessageListPage>> next
);

internal static class MessageListingInterception
{
    /// <summary>
    /// Wraps the registered storage so every listing through its monitoring API goes to <paramref name="interceptor"/>.
    /// Call it after the storage is registered.
    /// </summary>
    public static void InterceptMessageListing(this IServiceCollection services, MessageListInterceptor interceptor)
    {
        var descriptor = services.Last(static d => d.ServiceType == typeof(IDataStorage));
        services.Remove(descriptor);
        services.AddSingleton(sp =>
        {
            var inner =
                descriptor.ImplementationInstance as IDataStorage
                ?? (
                    descriptor.ImplementationFactory is not null
                        ? (IDataStorage)descriptor.ImplementationFactory(sp)
                        : (IDataStorage)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!)
                );

            var proxy = DispatchProxy.Create<IDataStorage, DataStorageProxy>();
            var typed = (DataStorageProxy)(object)proxy;
            typed.Inner = inner;
            typed.Interceptor = interceptor;

            return proxy;
        });
    }

#pragma warning disable CA1852 // False positive: DispatchProxy dynamically generates a subclass of TProxy at runtime
    private class DataStorageProxy : DispatchProxy
#pragma warning restore CA1852
    {
        public IDataStorage Inner { get; set; } = null!;

        public MessageListInterceptor Interceptor { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);

            if (
                string.Equals(targetMethod.Name, nameof(IDataStorage.GetMonitoringApi), StringComparison.Ordinal)
                && result is IMonitoringApi monitoring
            )
            {
                var proxy = Create<IMonitoringApi, MonitoringApiProxy>();
                var typed = (MonitoringApiProxy)(object)proxy;
                typed.Inner = monitoring;
                typed.Interceptor = Interceptor;

                return proxy;
            }

            return result;
        }
    }

#pragma warning disable CA1852 // False positive: DispatchProxy dynamically generates a subclass of TProxy at runtime
    private class MonitoringApiProxy : DispatchProxy
#pragma warning restore CA1852
    {
        public IMonitoringApi Inner { get; set; } = null!;

        public MessageListInterceptor Interceptor { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (!string.Equals(targetMethod!.Name, nameof(IMonitoringApi.ListMessagesAsync), StringComparison.Ordinal))
            {
                return targetMethod.Invoke(Inner, args);
            }

            return Interceptor((MessageListQuery)args![0]!, (CancellationToken)args[3]!, () =>
                (ValueTask<MessageListPage>)targetMethod.Invoke(Inner, args)!
            );
        }
    }
}
