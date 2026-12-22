// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Keeps the original query string, key casing and order. Most requests change one value, so store it inline and
/// allocate a dictionary only when a second key changes. A replacement query goes to the original feature.
/// </summary>
internal sealed class RewrittenQueryFeature(HttpRequest request) : IQueryFeature, IQueryCollection
{
    private readonly IQueryCollection _source = request.Query;
    private readonly IQueryFeature _inner = request.HttpContext.Features.GetRequiredFeature<IQueryFeature>();
    private readonly QueryString _original = request.QueryString;
    private string? _key;
    private StringValues _value;
    private Dictionary<string, StringValues>? _more;
    private bool _assigned;

    public void Replace(string name, StringValues value)
    {
        if (_key is null || string.Equals(name, _key, StringComparison.OrdinalIgnoreCase))
        {
            _key = name;
            _value = value;
            return;
        }

        _more ??= new(StringComparer.OrdinalIgnoreCase);
        _more[name] = value;
    }

    public void Install() => request.HttpContext.Features.Set<IQueryFeature>(this);

    public IQueryCollection Query
    {
        get => !_assigned && request.QueryString == _original ? this : _inner.Query;
        set
        {
            _assigned = true;
            _inner.Query = value;
        }
    }

    public int Count => _source.Count;
    public ICollection<string> Keys => _source.Keys;

    public bool ContainsKey(string key) => _source.ContainsKey(key);

    public StringValues this[string key] => TryGetValue(key, out var value) ? value : StringValues.Empty;

    public bool TryGetValue(string key, out StringValues value)
    {
        if (string.Equals(key, _key, StringComparison.OrdinalIgnoreCase))
        {
            value = _value;
            return true;
        }

        return (_more is not null && _more.TryGetValue(key, out value)) || _source.TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator()
    {
        foreach (var key in _source.Keys)
        {
            yield return new(key, this[key]);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
