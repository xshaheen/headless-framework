// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>A form with the values of some of its keys replaced.</summary>
internal sealed class RewrittenFormCollection(IFormCollection source) : IFormCollection
{
    private ReplacedValues _replaced;

    /// <summary>The form as the client sent it.</summary>
    public IFormCollection Source => source;

    public int Count => source.Count;

    public ICollection<string> Keys => source.Keys;

    public IFormFileCollection Files => source.Files;

    public StringValues this[string key] => _replaced.TryGet(key, out var value) ? value : source[key];

    /// <summary>Replaces the value of a key the form holds.</summary>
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
