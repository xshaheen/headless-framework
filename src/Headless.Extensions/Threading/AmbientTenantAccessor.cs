// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Threading;

/// <summary>
/// Process-wide async-flow-local tenant slot shared between <c>AsyncLocalCurrentTenantAccessor</c> and
/// <c>EventContext.Capture</c>, so domain event capture observes the ambient tenant without pulling
/// <c>Headless.MultiTenancy.Abstractions</c> (and its DI/Hosting dependencies) into <c>Headless.Domain</c>.
/// </summary>
internal static class AmbientTenantAccessor
{
    private static readonly AmbientValue<TenantInformation> _Current = new();

    public static TenantInformation? Current => _Current.Current;

    [MustDisposeResource]
    public static IDisposable Push(TenantInformation? tenant) => _Current.Push(tenant);
}
