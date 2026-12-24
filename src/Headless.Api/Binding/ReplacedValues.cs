// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// The few values of a request collection that changed. Most requests change one, so it is held inline and a dictionary
/// is allocated only when a second key changes.
/// </summary>
internal struct ReplacedValues
{
    private string? _key;
    private StringValues _value;
    private Dictionary<string, StringValues>? _more;

    public void Set(string key, StringValues value)
    {
        if (_key is null || string.Equals(key, _key, StringComparison.OrdinalIgnoreCase))
        {
            _key = key;
            _value = value;

            return;
        }

        _more ??= [with(StringComparer.OrdinalIgnoreCase)];
        _more[key] = value;
    }

    public readonly bool TryGet(string key, out StringValues value)
    {
        if (string.Equals(key, _key, StringComparison.OrdinalIgnoreCase))
        {
            value = _value;

            return true;
        }

        value = default;

        return _more is not null && _more.TryGetValue(key, out value);
    }
}
