// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// The request's query with its enum values already spelled as member names. It takes the place of ASP.NET Core's own
/// parse, so binding an enum reads the query string once.
/// </summary>
/// <remarks>
/// <see cref="HttpRequest.QueryString"/> keeps the client's text. A query string or collection assigned later, as an
/// error page re-execution does, is read by ASP.NET Core's feature again.
/// </remarks>
internal sealed class RewrittenQueryFeature(HttpContext context, string queryString, int capacity)
    : IRewrittenQueryFeature,
        IQueryCollection
{
    private readonly KeyValuePair<string, StringValues>[] _entries = new KeyValuePair<string, StringValues>[capacity];
    private bool _assigned;

    public IQueryFeature? Original => _assigned ? Inner : null;

    public int Count { get; private set; }

    public ICollection<string> Keys => Array.ConvertAll(_entries[..Count], x => x.Key);

    public StringValues this[string key] => TryGetValue(key, out var value) ? value : StringValues.Empty;

    public IQueryCollection Query
    {
        get =>
            !_assigned && string.Equals(context.Request.QueryString.Value, queryString, StringComparison.Ordinal)
                ? this
                : Inner.Query;
        set
        {
            _assigned = true;
            Inner.Query = value;
        }
    }

    private IQueryFeature Inner => field ??= new QueryFeature(context.Features);

    /// <summary>The position of <paramref name="key"/>, in any casing, or -1.</summary>
    public int IndexOf(ReadOnlySpan<char> key)
    {
        for (var index = 0; index < Count; index++)
        {
            if (key.Equals(_entries[index].Key, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    public void Add(string key, StringValues value) => _entries[Count++] = new(key, value);

    /// <summary>Adds a repeated value under the casing the client wrote second, as ASP.NET Core does.</summary>
    public void Append(int index, string key, StringValues value)
    {
        var (current, values) = _entries[index];
        _entries[index] = new(values.Count == 1 ? key : current, StringValues.Concat(values, value));
    }

    /// <summary>Whether the last value added at <paramref name="index"/> is empty or white space.</summary>
    public bool EndsBlank(int index) => string.IsNullOrWhiteSpace(_entries[index].Value[^1]);

    public bool ContainsKey(string key) => IndexOf(Argument.IsNotNull(key)) >= 0;

    public bool TryGetValue(string key, out StringValues value)
    {
        var index = IndexOf(Argument.IsNotNull(key));
        value = index < 0 ? default : _entries[index].Value;

        return index >= 0;
    }

    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator() => _entries.Take(Count).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
