// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus.Internal;

/// <summary>
/// Keeps what a store loaded about each upload for the rest of the current HTTP request.
/// </summary>
/// <typeparam name="TEntry">the store's view of one upload, including the version its next write is conditional on</typeparam>
/// <remarks>
/// tusdotnet calls several store methods per HEAD and PATCH, and each would otherwise read storage again. A store sets
/// the entry after every successful write, so the writes of one request chain their versions instead of failing on
/// their own earlier write, and removes it after a failed write, because the in-memory view was changed for a write
/// that did not land. Outside an HTTP request, or without an accessor, nothing is kept and every call reads storage.
/// <para>
/// The key names one upload of one tenant. A file id alone is not enough: code that changes the ambient tenant
/// inside one request must never be handed the upload another tenant holds under the same id, so a store that
/// keeps uploads per tenant puts the tenant into the key.
/// </para>
/// <para>
/// Entries are keyed weakly per <see cref="HttpContext"/> in a thread-safe map rather than mutating
/// <see cref="HttpContext.Items"/> directly, so concurrent calls within one request (such as parallel
/// <see cref="ITusUploads"/> reads) never race on a non-concurrent dictionary.
/// </para>
/// </remarks>
internal sealed class TusRequestMemo<TEntry>(IHttpContextAccessor? httpContextAccessor)
    where TEntry : class
{
    private readonly ConditionalWeakTable<HttpContext, ConcurrentDictionary<string, TEntry>> _entries = [];

    public bool TryGet(string key, [NotNullWhen(true)] out TEntry? entry)
    {
        entry = null;

        return httpContextAccessor?.HttpContext is { } context
            && _entries.TryGetValue(context, out var entries)
            && entries.TryGetValue(key, out entry);
    }

    public void Set(string key, TEntry entry)
    {
        if (httpContextAccessor?.HttpContext is not { } context)
        {
            return;
        }

        var entries = _entries.GetValue(context, static _ => new ConcurrentDictionary<string, TEntry>(
            StringComparer.Ordinal
        ));
        entries[key] = entry;
    }

    public void Remove(string key)
    {
        if (httpContextAccessor?.HttpContext is { } context && _entries.TryGetValue(context, out var entries))
        {
            entries.TryRemove(key, out _);
        }
    }
}
