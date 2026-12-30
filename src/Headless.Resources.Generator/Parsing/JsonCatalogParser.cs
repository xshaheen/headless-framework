// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Generators;
using Microsoft.CodeAnalysis.Text;

namespace Headless.Resources.Generator.Parsing;

#pragma warning disable MA0048 // Parser AST types live alongside JsonCatalogParser.
internal enum JsonNodeKind
{
    Object,
    Array,
    String,
    Boolean,
    Other,
}

internal sealed class JsonNode(
    JsonNodeKind kind,
    LocationInfo location,
    string? stringValue = null,
    List<JsonProperty>? properties = null,
    List<JsonNode>? elements = null,
    bool? booleanValue = null
)
{
    public JsonNodeKind Kind { get; } = kind;
    public LocationInfo Location { get; } = location;
    public string? StringValue { get; } = stringValue;
    public List<JsonProperty>? Properties { get; } = properties;
    public List<JsonNode>? Elements { get; } = elements;
    public bool? BooleanValue { get; } = booleanValue;
}

internal sealed class JsonProperty(string name, LocationInfo nameLocation, JsonNode value)
{
    public string Name { get; } = name;
    public LocationInfo NameLocation { get; } = nameLocation;
    public JsonNode Value { get; } = value;
}

internal sealed class JsonParseResult(JsonNode? root, string? errorMessage, LocationInfo? errorLocation)
{
    public JsonNode? Root { get; } = root;
    public string? ErrorMessage { get; } = errorMessage;
    public LocationInfo? ErrorLocation { get; } = errorLocation;
}

/// <summary>
/// Zero-dependency RFC 8259 JSON parser tailored for <c>netstandard2.0</c> Roslyn source generators that preserves
/// exact character spans and line/column locations on every property key and value for clickable IDE diagnostics.
/// </summary>
internal sealed class JsonCatalogParser
{
    private const int _MaxDepth = 64;

    private readonly string _filePath;
    private readonly string _text;
    private readonly int[] _lineStarts;
    private int _pos;
    private int _depth;

    private JsonCatalogParser(string filePath, string text)
    {
        _filePath = filePath;
        _text = text;
        _lineStarts = _ComputeLineStarts(text);
        _pos = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
    }

    public static JsonParseResult Parse(string filePath, string text)
    {
        var parser = new JsonCatalogParser(filePath, text);
        return parser._ParseDocument();
    }

    private JsonParseResult _ParseDocument()
    {
        _SkipWhitespace();

        if (_pos >= _text.Length)
        {
            return new(root: null, "File is empty; expected a JSON object.", _CreateLocation(_pos, _pos));
        }

        if (!_TryParseValue(out var root, out var error, out var errorLocation))
        {
            return new(root: null, error, errorLocation);
        }

        _SkipWhitespace();

        if (_pos < _text.Length)
        {
            return new(root: null, $"Unexpected trailing character '{_text[_pos]}'.", _CreateLocation(_pos, _pos + 1));
        }

        if (root!.Kind != JsonNodeKind.Object)
        {
            return new(root: null, "Root JSON value must be an object.", root.Location);
        }

        return new(root, errorMessage: null, errorLocation: null);
    }

    private bool _TryParseValue(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        _SkipWhitespace();

        if (_pos >= _text.Length)
        {
            node = null;
            error = "Unexpected end of JSON input.";
            errorLocation = _CreateLocation(_pos, _pos);
            return false;
        }

        var ch = _text[_pos];

        return ch switch
        {
            '{' => _TryParseObject(out node, out error, out errorLocation),
            '"' => _TryParseStringNode(out node, out error, out errorLocation),
            '[' => _TryParseArray(out node, out error, out errorLocation),
            't' => _TryParseLiteral("true", out node, out error, out errorLocation),
            'f' => _TryParseLiteral("false", out node, out error, out errorLocation),
            'n' => _TryParseLiteral("null", out node, out error, out errorLocation),
            '-' or (>= '0' and <= '9') => _TryParseNumber(out node, out error, out errorLocation),
            _ => _Fail(
                $"Unexpected character '{ch}'.",
                _CreateLocation(_pos, _pos + 1),
                out node,
                out error,
                out errorLocation
            ),
        };
    }

    private bool _TryParseObject(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        if (_depth >= _MaxDepth)
        {
            return _Fail(
                $"JSON nesting depth exceeds maximum limit of {_MaxDepth.ToString(CultureInfo.InvariantCulture)}.",
                _CreateLocation(_pos, Math.Min(_pos + 1, _text.Length)),
                out node,
                out error,
                out errorLocation
            );
        }

        _depth++;
        try
        {
            return _TryParseObjectCore(out node, out error, out errorLocation);
        }
        finally
        {
            _depth--;
        }
    }

    private bool _TryParseObjectCore(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        var start = _pos;
        _pos++; // '{'
        _SkipWhitespace();

        var properties = new List<JsonProperty>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        if (_pos < _text.Length && _text[_pos] == '}')
        {
            _pos++;
            node = new JsonNode(JsonNodeKind.Object, _CreateLocation(start, _pos), properties: properties);
            error = null;
            errorLocation = null;
            return true;
        }

        while (true)
        {
            _SkipWhitespace();

            if (_pos >= _text.Length || _text[_pos] != '"')
            {
                return _Fail(
                    "Expected property name string in JSON object.",
                    _CreateLocation(_pos, Math.Min(_pos + 1, _text.Length)),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            if (!_TryParseStringRaw(out var name, out var nameLoc, out error, out errorLocation))
            {
                node = null;
                return false;
            }

            if (!seenNames.Add(name!))
            {
                return _Fail($"Duplicate JSON property '{name}'.", nameLoc!, out node, out error, out errorLocation);
            }

            _SkipWhitespace();

            if (_pos >= _text.Length || _text[_pos] != ':')
            {
                return _Fail(
                    $"Expected ':' after property '{name}'.",
                    _CreateLocation(_pos, Math.Min(_pos + 1, _text.Length)),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            _pos++; // ':'

            if (!_TryParseValue(out var value, out error, out errorLocation))
            {
                node = null;
                return false;
            }

            properties.Add(new JsonProperty(name!, nameLoc!, value!));
            _SkipWhitespace();

            if (_pos >= _text.Length)
            {
                return _Fail(
                    "Unterminated JSON object; expected ',' or '}'.",
                    _CreateLocation(start, _pos),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            if (_text[_pos] == ',')
            {
                _pos++;
                continue;
            }

            if (_text[_pos] == '}')
            {
                _pos++;
                node = new JsonNode(JsonNodeKind.Object, _CreateLocation(start, _pos), properties: properties);
                error = null;
                errorLocation = null;
                return true;
            }

            return _Fail(
                $"Expected ',' or '}}' in JSON object, found '{_text[_pos]}'.",
                _CreateLocation(_pos, _pos + 1),
                out node,
                out error,
                out errorLocation
            );
        }
    }

    private bool _TryParseStringNode(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        if (!_TryParseStringRaw(out var value, out var location, out error, out errorLocation))
        {
            node = null;
            return false;
        }

        node = new JsonNode(JsonNodeKind.String, location!, stringValue: value);
        return true;
    }

    private bool _TryParseStringRaw(
        out string? value,
        out LocationInfo? location,
        out string? error,
        out LocationInfo? errorLocation
    )
    {
        var start = _pos;
        _pos++; // opening '"'
        var sb = new StringBuilder();

        while (_pos < _text.Length)
        {
            var ch = _text[_pos++];

            if (ch == '"')
            {
                value = sb.ToString();
                location = _CreateLocation(start, _pos);
                error = null;
                errorLocation = null;
                return true;
            }

            if (ch < 0x20)
            {
                value = null;
                location = null;
                error = "Unescaped control character in JSON string.";
                errorLocation = _CreateLocation(_pos - 1, _pos);
                return false;
            }

            if (ch != '\\')
            {
                if (char.IsHighSurrogate(ch))
                {
                    if (_pos >= _text.Length || !char.IsLowSurrogate(_text[_pos]))
                    {
                        value = null;
                        location = null;
                        error = "Unpaired high UTF-16 surrogate in JSON string.";
                        errorLocation = _CreateLocation(_pos - 1, _pos);
                        return false;
                    }

                    sb.Append(ch);
                    sb.Append(_text[_pos++]);
                    continue;
                }

                if (char.IsLowSurrogate(ch))
                {
                    value = null;
                    location = null;
                    error = "Unpaired low UTF-16 surrogate in JSON string.";
                    errorLocation = _CreateLocation(_pos - 1, _pos);
                    return false;
                }

                sb.Append(ch);
                continue;
            }

            if (_pos >= _text.Length)
            {
                break;
            }

            var escape = _text[_pos++];
            switch (escape)
            {
                case '"':
                    sb.Append('"');
                    break;
                case '\\':
                    sb.Append('\\');
                    break;
                case '/':
                    sb.Append('/');
                    break;
                case 'b':
                    sb.Append('\b');
                    break;
                case 'f':
                    sb.Append('\f');
                    break;
                case 'n':
                    sb.Append('\n');
                    break;
                case 'r':
                    sb.Append('\r');
                    break;
                case 't':
                    sb.Append('\t');
                    break;
                case 'u':
                    if (!_TryReadUnicodeEscape(out var codeUnit, out error, out errorLocation))
                    {
                        value = null;
                        location = null;
                        return false;
                    }

                    var decodedChar = (char)codeUnit;
                    if (char.IsHighSurrogate(decodedChar))
                    {
                        var highStart = _pos - 6;
                        if (_pos + 2 > _text.Length || _text[_pos] != '\\' || _text[_pos + 1] != 'u')
                        {
                            value = null;
                            location = null;
                            error = "Unpaired high UTF-16 surrogate escape in JSON string.";
                            errorLocation = _CreateLocation(highStart, _pos);
                            return false;
                        }

                        _pos += 2;
                        if (!_TryReadUnicodeEscape(out var lowCodeUnit, out error, out errorLocation))
                        {
                            value = null;
                            location = null;
                            return false;
                        }

                        var lowChar = (char)lowCodeUnit;
                        if (!char.IsLowSurrogate(lowChar))
                        {
                            value = null;
                            location = null;
                            error = "Unpaired high UTF-16 surrogate escape in JSON string.";
                            errorLocation = _CreateLocation(highStart, _pos);
                            return false;
                        }

                        sb.Append(decodedChar);
                        sb.Append(lowChar);
                        break;
                    }

                    if (char.IsLowSurrogate(decodedChar))
                    {
                        value = null;
                        location = null;
                        error = "Unpaired low UTF-16 surrogate escape in JSON string.";
                        errorLocation = _CreateLocation(_pos - 6, _pos);
                        return false;
                    }

                    sb.Append(decodedChar);
                    break;
                default:
                    value = null;
                    location = null;
                    error = $"Invalid escape sequence '\\{escape}' in JSON string.";
                    errorLocation = _CreateLocation(_pos - 2, _pos);
                    return false;
            }
        }

        value = null;
        location = null;
        error = "Unterminated JSON string literal.";
        errorLocation = _CreateLocation(start, _pos);
        return false;
    }

    private bool _TryReadUnicodeEscape(out ushort codeUnit, out string? error, out LocationInfo? errorLocation)
    {
        if (_pos + 4 > _text.Length)
        {
            codeUnit = 0;
            error = "Incomplete Unicode escape sequence in JSON string.";
            errorLocation = _CreateLocation(_pos - 2, _text.Length);
            return false;
        }

        var hex = _text.Substring(_pos, 4);
        if (!ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out codeUnit))
        {
            error = $"Invalid Unicode escape '\\u{hex}' in JSON string.";
            errorLocation = _CreateLocation(_pos - 2, _pos + 4);
            return false;
        }

        _pos += 4;
        error = null;
        errorLocation = null;
        return true;
    }

    private bool _TryParseArray(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        if (_depth >= _MaxDepth)
        {
            return _Fail(
                $"JSON nesting depth exceeds maximum limit of {_MaxDepth.ToString(CultureInfo.InvariantCulture)}.",
                _CreateLocation(_pos, Math.Min(_pos + 1, _text.Length)),
                out node,
                out error,
                out errorLocation
            );
        }

        _depth++;
        try
        {
            return _TryParseArrayCore(out node, out error, out errorLocation);
        }
        finally
        {
            _depth--;
        }
    }

    private bool _TryParseArrayCore(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        var start = _pos;
        _pos++; // '['
        _SkipWhitespace();

        var elements = new List<JsonNode>();

        if (_pos < _text.Length && _text[_pos] == ']')
        {
            _pos++;
            node = new JsonNode(JsonNodeKind.Array, _CreateLocation(start, _pos), elements: elements);
            error = null;
            errorLocation = null;
            return true;
        }

        while (true)
        {
            if (!_TryParseValue(out var element, out error, out errorLocation))
            {
                node = null;
                return false;
            }

            elements.Add(element!);
            _SkipWhitespace();

            if (_pos >= _text.Length)
            {
                return _Fail(
                    "Unterminated JSON array.",
                    _CreateLocation(start, _pos),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            if (_text[_pos] == ',')
            {
                _pos++;
                continue;
            }

            if (_text[_pos] == ']')
            {
                _pos++;
                node = new JsonNode(JsonNodeKind.Array, _CreateLocation(start, _pos), elements: elements);
                error = null;
                errorLocation = null;
                return true;
            }

            return _Fail(
                $"Expected ',' or ']' in JSON array, found '{_text[_pos]}'.",
                _CreateLocation(_pos, _pos + 1),
                out node,
                out error,
                out errorLocation
            );
        }
    }

    private bool _TryParseLiteral(
        string literal,
        out JsonNode? node,
        out string? error,
        out LocationInfo? errorLocation
    )
    {
        var start = _pos;

        if (
            _pos + literal.Length <= _text.Length
            && string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) == 0
        )
        {
            _pos += literal.Length;
            node = literal switch
            {
                "true" => new JsonNode(JsonNodeKind.Boolean, _CreateLocation(start, _pos), booleanValue: true),
                "false" => new JsonNode(JsonNodeKind.Boolean, _CreateLocation(start, _pos), booleanValue: false),
                _ => new JsonNode(JsonNodeKind.Other, _CreateLocation(start, _pos)),
            };
            error = null;
            errorLocation = null;
            return true;
        }

        return _Fail(
            $"Unexpected token starting at '{_text[_pos]}'.",
            _CreateLocation(start, Math.Min(start + literal.Length, _text.Length)),
            out node,
            out error,
            out errorLocation
        );
    }

    private bool _TryParseNumber(out JsonNode? node, out string? error, out LocationInfo? errorLocation)
    {
        var start = _pos;

        if (_text[_pos] == '-')
        {
            _pos++;
        }

        if (_pos >= _text.Length || !_IsAsciiDigit(_text[_pos]))
        {
            return _Fail(
                "Invalid JSON number.",
                _CreateLocation(start, Math.Min(_pos + 1, _text.Length)),
                out node,
                out error,
                out errorLocation
            );
        }

        if (_text[_pos] == '0')
        {
            _pos++;
        }
        else
        {
            while (_pos < _text.Length && _IsAsciiDigit(_text[_pos]))
            {
                _pos++;
            }
        }

        if (_pos < _text.Length && _text[_pos] == '.')
        {
            _pos++;
            if (_pos >= _text.Length || !_IsAsciiDigit(_text[_pos]))
            {
                return _Fail(
                    "Invalid fractional part in JSON number.",
                    _CreateLocation(start, _pos),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            while (_pos < _text.Length && _IsAsciiDigit(_text[_pos]))
            {
                _pos++;
            }
        }

        if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
        {
            _pos++;
            if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-'))
            {
                _pos++;
            }

            if (_pos >= _text.Length || !_IsAsciiDigit(_text[_pos]))
            {
                return _Fail(
                    "Invalid exponent in JSON number.",
                    _CreateLocation(start, _pos),
                    out node,
                    out error,
                    out errorLocation
                );
            }

            while (_pos < _text.Length && _IsAsciiDigit(_text[_pos]))
            {
                _pos++;
            }
        }

        node = new JsonNode(JsonNodeKind.Other, _CreateLocation(start, _pos));
        error = null;
        errorLocation = null;
        return true;
    }

    private static bool _IsAsciiDigit(char ch) => ch is >= '0' and <= '9';

    private void _SkipWhitespace()
    {
        while (_pos < _text.Length)
        {
            var ch = _text[_pos];
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                _pos++;
            }
            else
            {
                break;
            }
        }
    }

    private static bool _Fail(
        string message,
        LocationInfo location,
        out JsonNode? node,
        out string? error,
        out LocationInfo? errorLocation
    )
    {
        node = null;
        error = message;
        errorLocation = location;
        return false;
    }

    private LocationInfo _CreateLocation(int startOffset, int endOffset)
    {
        var clampedStart = Math.Max(0, Math.Min(startOffset, _text.Length));
        var clampedEnd = Math.Max(clampedStart, Math.Min(endOffset, _text.Length));

        var startPos = _GetLinePosition(clampedStart);
        var endPos = _GetLinePosition(clampedEnd);

        return new LocationInfo(
            _filePath,
            TextSpan.FromBounds(clampedStart, clampedEnd),
            new LinePositionSpan(startPos, endPos)
        );
    }

    private LinePosition _GetLinePosition(int offset)
    {
        var lineIndex = Array.BinarySearch(_lineStarts, offset);
        if (lineIndex < 0)
        {
            lineIndex = ~lineIndex - 1;
        }

        if (lineIndex < 0)
        {
            lineIndex = 0;
        }

        return new LinePosition(lineIndex, offset - _lineStarts[lineIndex]);
    }

    private static int[] _ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                starts.Add(i + 1);
            }
            else if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return [.. starts];
    }
}
