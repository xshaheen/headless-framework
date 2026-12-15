// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Messaging.Persistence;

/// <summary>
/// Intercepts the write itself, including writes that bypass the dispatcher. Unlike post-commit observers,
/// an interceptor can abort the call by throwing. The caller still owns the transaction.
/// </summary>
internal interface IOutboxStoreInterceptor
{
    void BeforeStore(string name, MediumMessage message, DbTransaction? transaction);

    void AfterStore(string name, MediumMessage message, DbTransaction? transaction);
}
