// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging.Persistence;

namespace Headless.Messaging.Testing.Internal;

internal sealed class OutboxStoreInterceptor(
    Action<OutboxStoreContext>? beforeStore,
    Action<OutboxStoreContext>? afterStore
) : IOutboxStoreInterceptor
{
    public void BeforeStore(string name, MediumMessage message, DbTransaction? transaction) =>
        beforeStore?.Invoke(new OutboxStoreContext(name, message, transaction));

    public void AfterStore(string name, MediumMessage message, DbTransaction? transaction) =>
        afterStore?.Invoke(new OutboxStoreContext(name, message, transaction));
}
