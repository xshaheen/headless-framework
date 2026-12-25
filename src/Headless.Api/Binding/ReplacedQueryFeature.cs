// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// A query ASP.NET Core already parsed, because middleware read it, with the values of some of its keys replaced.
/// <see cref="RewrittenQueryFeature"/> serves a query nothing has read yet.
/// </summary>
internal sealed class ReplacedQueryFeature(IQueryFeature inner, IQueryCollection source)
    : IRewrittenQueryFeature,
        IQueryCollection
{
    private ReplacedValues _replaced;

    public IQueryFeature Original => inner;

    public int Count => source.Count;

    public ICollection<string> Keys => source.Keys;

    public StringValues this[string key] => _replaced.TryGet(key, out var value) ? value : source[key];

    // ASP.NET Core returns another collection once the query or the query string is assigned again.
    public IQueryCollection Query
    {
        get => inner.Query is var current && ReferenceEquals(current, source) ? this : current;
        set => inner.Query = value;
    }

    /// <summary>Replaces the value of a key the query holds.</summary>
    public void Replace(string key, StringValues value) => _replaced.Set(key, value);

    public bool ContainsKey(string key) => source.ContainsKey(key);

    public bool TryGetValue(string key, out StringValues value) =>
        _replaced.TryGet(key, out value) || source.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator()
    {
        foreach (var (key, _) in source)
        {
            yield return new(key, this[key]);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
