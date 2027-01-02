// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Headless.Serializer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>
/// Writes the route values of a request, and the version its <c>If-Match</c> header names, into its JSON body before
/// ASP.NET Core reads it, so one flat record takes its id from the route and the rest from the body.
/// </summary>
/// <remarks>
/// <para>
/// The route wins: the client's own copy of such a member is dropped, whatever its casing or escaping, and the route
/// value is added last. Dropping it also matters because the web defaults refuse a JSON object that names a member twice.
/// </para>
/// <para>
/// Rewriting the body leaves the binding itself to ASP.NET Core, so content types, empty bodies, and malformed JSON get
/// the answers they get on every other endpoint, and filters see the request as the handler's argument.
/// </para>
/// </remarks>
internal sealed class RouteValueJson
{
    private const string _Json = "application/json";

    private static readonly SearchValues<char> _NumberCharacters = SearchValues.Create("+-.0123456789Ee");

    private readonly Member[] _members;
    private readonly bool _readsBody;
    private readonly bool _ignoresCase;
    private readonly JsonReaderOptions _readerOptions;
    private readonly RequestDelegate _next;

    public RouteValueJson(RouteBoundMembers bound, JsonSerializerOptions options, RequestDelegate next)
    {
        _members =
        [
            .. bound.Members.Select(static x =>
                _MemberOf(x.Property, context => context.Request.RouteValues.GetValueOrDefault(x.RouteName))
            ),
        ];

        if (bound.Version is { } version)
        {
            _members = [.. _members, _MemberOf(version, IfMatchValue.Of(version.PropertyType))];
        }

        _readsBody = bound.ReadsBody;
        _ignoresCase = options.PropertyNameCaseInsensitive;
        _readerOptions = new()
        {
            AllowTrailingCommas = options.AllowTrailingCommas,
            CommentHandling = options.ReadCommentHandling,
            MaxDepth = options.MaxDepth,
        };
        _next = next;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (!_readsBody)
        {
            return _InvokeWithoutBodyAsync(context);
        }

        // ASP.NET Core refuses each of these without reading the body, so no value the client sent can reach the request.
        return
            context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody is true
            && context.Request.HasJsonContentType()
            && _TryGetEncoding(context.Request, out var encoding)
            ? _InvokeWithBodyAsync(context, encoding)
            : _next(context);
    }

    private async Task _InvokeWithoutBodyAsync(HttpContext context)
    {
        using var json = new PooledByteBufferWriter();
        json.Write("{"u8);
        _AppendValues(json, context, isFirst: true);

        var detection = context.Features.Get<IHttpRequestBodyDetectionFeature>();
        context.Features.Set<IHttpRequestBodyDetectionFeature>(HasBody.Instance);

        try
        {
            await _InvokeNextAsync(context, json).ConfigureAwait(false);
        }
        finally
        {
            context.Features.Set(detection);
        }
    }

    private async Task _InvokeWithBodyAsync(HttpContext context, Encoding? encoding)
    {
        using var json = new PooledByteBufferWriter(
            (int)Math.Clamp(context.Request.ContentLength ?? 0, 0, 64 * 1024) + 128
        );

        if (encoding is null)
        {
            await _MergeAsync(context, context.Request.BodyReader, json).ConfigureAwait(false);
        }
        else
        {
            var utf8 = Encoding.CreateTranscodingStream(context.Request.Body, encoding, Encoding.UTF8, leaveOpen: true);

            await using (utf8.ConfigureAwait(false))
            {
                var reader = PipeReader.Create(utf8, new StreamPipeReaderOptions(leaveOpen: true));
                await _MergeAsync(context, reader, json).ConfigureAwait(false);
                await reader.CompleteAsync().ConfigureAwait(false);
            }
        }

        await _InvokeNextAsync(context, json).ConfigureAwait(false);
    }

    private async Task _InvokeNextAsync(HttpContext context, PooledByteBufferWriter json)
    {
        var request = context.Request;
        var (body, contentType) = (request.Body, request.ContentType);
        _ = MemoryMarshal.TryGetArray(json.WrittenMemory, out var bytes);
        var stream = new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false);

        await using (stream.ConfigureAwait(false))
        {
            request.Body = stream;
            request.ContentType = _Json;

            try
            {
                await _next(context).ConfigureAwait(false);
            }
            finally
            {
                request.Body = body;
                request.ContentType = contentType;
            }
        }
    }

    private async Task _MergeAsync(HttpContext context, PipeReader reader, PooledByteBufferWriter output)
    {
        ReadResult read;

        while (true)
        {
            read = await reader.ReadAsync(context.RequestAborted).ConfigureAwait(false);

            if (read.IsCompleted)
            {
                break;
            }

            reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
        }

        try
        {
            _Merge(read.Buffer, context, output);
        }
        finally
        {
            reader.AdvanceTo(read.Buffer.End);
        }
    }

    private void _Merge(in ReadOnlySequence<byte> body, HttpContext context, PooledByteBufferWriter output)
    {
        if (body.IsSingleSegment)
        {
            _Merge(body.FirstSpan, context, output);

            return;
        }

        using var joined = new PooledByteBufferWriter(checked((int)body.Length));

        foreach (var segment in body)
        {
            joined.Write(segment.Span);
        }

        _Merge(joined.WrittenSpan, context, output);
    }

    // A body that is not one whole JSON object never gets its closing brace, so ASP.NET Core refuses what was written.
    private void _Merge(ReadOnlySpan<byte> json, HttpContext context, PooledByteBufferWriter output)
    {
        if (json.StartsWith(Encoding.UTF8.Preamble))
        {
            json = json[Encoding.UTF8.Preamble.Length..];
        }

        var reader = new Utf8JsonReader(json, _readerOptions);

        try
        {
            if (!_ReadPastComments(ref reader))
            {
                return;
            }

            if (reader.TokenType is not JsonTokenType.StartObject)
            {
                // A body of null is a missing request, which the endpoint answers for.
                if (reader.TokenType is JsonTokenType.Null && !_ReadPastComments(ref reader))
                {
                    output.Write("null"u8);
                }

                return;
            }

            output.Write("{"u8);
            var isFirst = _CopyMembers(json, ref reader, output);

            if (!_ReadPastComments(ref reader))
            {
                _AppendValues(output, context, isFirst);
            }
        }
#pragma warning disable ERP022 // Deliberate: what was written so far is not valid JSON either, and ASP.NET Core reports it.
        catch (JsonException) { }
#pragma warning restore ERP022
    }

    private bool _CopyMembers(ReadOnlySpan<byte> json, ref Utf8JsonReader reader, PooledByteBufferWriter output)
    {
        var isFirst = true;

        while (_ReadPastComments(ref reader) && reader.TokenType is not JsonTokenType.EndObject)
        {
            var start = (int)reader.TokenStartIndex;
            var isTakenElsewhere = _IsTakenElsewhere(ref reader);
            reader.Skip();

            if (!isTakenElsewhere)
            {
                _Separate(output, ref isFirst);
                output.Write(json[start..(int)reader.BytesConsumed]);
            }
        }

        return isFirst;
    }

    private static bool _ReadPastComments(ref Utf8JsonReader reader)
    {
        while (reader.Read())
        {
            if (reader.TokenType is not JsonTokenType.Comment)
            {
                return true;
            }
        }

        return false;
    }

    // Almost every name is plain ASCII, which is compared in place without allocating.
    private bool _IsTakenElsewhere(ref Utf8JsonReader reader)
    {
        var isPlain = !reader.ValueIsEscaped && Ascii.IsValid(reader.ValueSpan);
        var text = isPlain ? null : reader.GetString();

        foreach (var member in _members)
        {
            var isSame =
                text is not null
                    ? string.Equals(
                        text,
                        member.Name,
                        _ignoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
                    )
                : _ignoresCase ? Ascii.EqualsIgnoreCase(reader.ValueSpan, member.Utf8Name)
                : reader.ValueSpan.SequenceEqual(member.Utf8Name);

            if (isSame)
            {
                return true;
            }
        }

        return false;
    }

    private void _AppendValues(PooledByteBufferWriter output, HttpContext context, bool isFirst)
    {
        foreach (var member in _members)
        {
            // An optional parameter the URL left out has no value, so the member is null, keeps its default, or is refused.
            if (member.Read(context) is not { } value)
            {
                if (member.IsNullWhenAbsent)
                {
                    _Separate(output, ref isFirst);
                    output.Write(member.Key);
                    output.Write("null"u8);
                }

                continue;
            }

            _Separate(output, ref isFirst);
            output.Write(member.Key);
            _WriteValue(output, Convert.ToString(value, CultureInfo.InvariantCulture)!, member.IsNumberOrBoolean);
        }

        output.Write("}"u8);
    }

    private static void _Separate(PooledByteBufferWriter output, ref bool isFirst)
    {
        if (!isFirst)
        {
            output.Write(","u8);
        }

        isFirst = false;
    }

    // Only text made of number characters goes in without quotes, so a route value can never add a member of its own.
    private static void _WriteValue(PooledByteBufferWriter output, string text, bool isNumberOrBoolean)
    {
        if (isNumberOrBoolean && bool.TryParse(text, out var flag))
        {
            output.Write(flag ? "true"u8 : "false"u8);
        }
        else if (
            isNumberOrBoolean
            && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
        )
        {
            // JSON refuses 007 and +7, which ASP.NET Core binds from a route.
            output.Advance(Encoding.UTF8.GetBytes(number.ToString(CultureInfo.InvariantCulture), output.GetSpan(20)));
        }
        else if (isNumberOrBoolean && text.Length > 0 && !text.AsSpan().ContainsAnyExcept(_NumberCharacters))
        {
            output.Advance(Encoding.UTF8.GetBytes(text, output.GetSpan(text.Length)));
        }
        else
        {
            output.Write("\""u8);
            output.Write(JsonEncodedText.Encode(text).EncodedUtf8Bytes);
            output.Write("\""u8);
        }
    }

    // A nullable member with no default of its own, which the JSON contract would refuse as missing.
    private static bool _IsNullWhenAbsent(JsonPropertyInfo property) =>
        property.AssociatedParameter is { } parameter
            ? parameter is { IsNullable: true, HasDefaultValue: false }
            : property is { IsRequired: true, IsSetNullable: true };

    private static bool _IsNumberOrBoolean(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        type = PrimitiveValueType.Of(type) ?? type;

        return !type.IsEnum
            && Type.GetTypeCode(type) is TypeCode.Boolean or (>= TypeCode.SByte and <= TypeCode.Decimal);
    }

    // No encoding stands for UTF-8, which needs no conversion. ASP.NET Core refuses a charset .NET does not know.
    private static bool _TryGetEncoding(HttpRequest request, out Encoding? encoding)
    {
        encoding = null;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) || !mediaType.Charset.HasValue)
        {
            return true;
        }

        try
        {
            var declared = Encoding.GetEncoding(HeaderUtilities.RemoveQuotes(mediaType.Charset).ToString());
            encoding = declared.CodePage == Encoding.UTF8.CodePage ? null : declared;

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static Member _MemberOf(JsonPropertyInfo property, Func<HttpContext, object?> read) =>
        new(
            read,
            property.Name,
            Encoding.UTF8.GetBytes(property.Name),
            Encoding.UTF8.GetBytes($"\"{JsonEncodedText.Encode(property.Name)}\":"),
            _IsNumberOrBoolean(property.PropertyType),
            _IsNullWhenAbsent(property)
        );

    private sealed record Member(
        Func<HttpContext, object?> Read,
        string Name,
        byte[] Utf8Name,
        byte[] Key,
        bool IsNumberOrBoolean,
        bool IsNullWhenAbsent
    );

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public static readonly HasBody Instance = new();

        public bool CanHaveBody => true;
    }
}
