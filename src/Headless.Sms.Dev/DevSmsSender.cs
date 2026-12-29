// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Diagnostics;
using Headless.Checks;
using Headless.Context;
using Headless.Sms.Dev.Internal;

namespace Headless.Sms.Dev;

/// <summary>
/// Captures each message in <see cref="ISmsCaptureStore"/>, and appends a plain-text copy to a file when
/// <see cref="DevSmsOptions.FilePath"/> is set, instead of delivering it.
/// </summary>
/// <remarks>
/// A file that cannot be written returns a failed response, as a real provider reports a transport fault, and the
/// capture records the error. No SMS is ever sent.
/// </remarks>
internal sealed class DevSmsSender(
    DevSmsOptions options,
    SmsCaptureStore store,
    string senderName = "",
    ICorrelationIdProvider? correlationIdProvider = null,
    DevSmsFileWriteLocks? fileWriteLocks = null
) : ISmsSender, IBulkSmsSender, IDisposable
{
    private const string _Separator = "--------------------";
    private readonly DevSmsOptions _options = Argument.IsNotNull(options);
    private readonly SmsCaptureStore _store = Argument.IsNotNull(store);
    private readonly string _senderName = Argument.IsNotNull(senderName);
    private readonly DevSmsFileWriteLocks _fileWriteLocks = fileWriteLocks ?? new DevSmsFileWriteLocks();
    private readonly bool _ownsFileWriteLocks = fileWriteLocks is null;

    public async ValueTask<SendSingleSmsResponse> SendAsync(
        SendSingleSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destination);
        Argument.IsNotEmpty(request.Text);

        cancellationToken.ThrowIfCancellationRequested();

        return await _SendAsync(
                request.MessageId,
                [request.Destination],
                isBulk: false,
                request.Text,
                request.Properties,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<SendBulkSmsResponse> SendBulkAsync(
        SendBulkSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destinations);
        Argument.IsNotEmpty(request.Destinations);
        Argument.IsNotEmpty(request.Text);

        foreach (var destination in request.Destinations)
        {
            Argument.IsNotNull(destination, paramName: nameof(request));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var outcome = await _SendAsync(
                request.MessageId,
                [.. request.Destinations],
                isBulk: true,
                request.Text,
                request.Properties,
                cancellationToken
            )
            .ConfigureAwait(false);

        return SendBulkSmsResponse.FromAggregate(request.Destinations, outcome);
    }

    public void Dispose()
    {
        if (_ownsFileWriteLocks)
        {
            _fileWriteLocks.Dispose();
        }
    }

    private async ValueTask<SendSingleSmsResponse> _SendAsync(
        string? messageId,
        SmsRequestDestination[] destinations,
        bool isBulk,
        string text,
        IDictionary<string, object>? properties,
        CancellationToken cancellationToken
    )
    {
        // Copy the caller's dictionary so a later change to it leaves the capture intact.
        var propertiesSnapshot = properties is null
            ? null
            : new Dictionary<string, object>(properties, StringComparer.Ordinal);

        if (_options.FilePath is { } filePath)
        {
            try
            {
                await _AppendToFileAsync(filePath, messageId, destinations, text, properties, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _Capture(messageId, destinations, isBulk, text, propertiesSnapshot, e.Message);

                return SendSingleSmsResponse.Failed(e.Message);
            }
        }

        var captured = _Capture(messageId, destinations, isBulk, text, propertiesSnapshot, failureError: null);

        return SendSingleSmsResponse.Succeeded(captured.Id.ToString());
    }

    private CapturedSms _Capture(
        string? messageId,
        SmsRequestDestination[] destinations,
        bool isBulk,
        string text,
        IReadOnlyDictionary<string, object>? properties,
        string? failureError
    )
    {
        return _store.Add(
            new CapturedSms
            {
                SenderName = _senderName,
                Destinations = destinations,
                IsBulk = isBulk,
                Text = text,
                Segmentation = SmsSegmentation.Measure(text),
                MessageId = messageId,
                Properties = properties,
                FailureError = failureError,
                TraceId = Activity.Current?.TraceId.ToString(),
                CorrelationId = correlationIdProvider?.CorrelationId,
            }
        );
    }

    private async Task _AppendToFileAsync(
        string filePath,
        string? messageId,
        SmsRequestDestination[] destinations,
        string text,
        IDictionary<string, object>? properties,
        CancellationToken cancellationToken
    )
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrEmpty(messageId))
        {
            sb.Append("MessageId: ").AppendLine(messageId);
        }

        sb.Append("To: ").AppendLine(destinations.JoinAsString(", "));
        sb.Append("Text: ").AppendLine(text);

        if (properties is not null)
        {
            sb.Append("Properties: ").AppendLine(_SerializeProperties(properties));
        }

        sb.AppendLine(_Separator);

        // Multiple named development senders in one host can target the same file path;
        // serialize appends per normalized path so writes do not interleave or collide.
        using (await _fileWriteLocks.LockAsync(filePath, cancellationToken).ConfigureAwait(false))
        {
            var directory = Path.GetDirectoryName(filePath);

            // A bare file name has no folder part, and CreateDirectory rejects an empty path. A path that ends in a
            // separator names no file, so the append fails and must not leave an empty folder behind.
            if (!string.IsNullOrEmpty(directory) && !Path.EndsInDirectorySeparator(filePath))
            {
                Directory.CreateDirectory(directory);
            }

            await File.AppendAllTextAsync(filePath, sb.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    private static string _SerializeProperties(IDictionary<string, object> properties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            foreach (var (key, value) in properties)
            {
                writer.WritePropertyName(key);
                _WritePropertyValue(writer, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void _WritePropertyValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte n:
                writer.WriteNumberValue(n);
                break;
            case sbyte n:
                writer.WriteNumberValue(n);
                break;
            case short n:
                writer.WriteNumberValue(n);
                break;
            case ushort n:
                writer.WriteNumberValue(n);
                break;
            case int n:
                writer.WriteNumberValue(n);
                break;
            case uint n:
                writer.WriteNumberValue(n);
                break;
            case long n:
                writer.WriteNumberValue(n);
                break;
            case ulong n:
                writer.WriteNumberValue(n);
                break;
            case float n when float.IsFinite(n):
                writer.WriteNumberValue(n);
                break;
            case double n when double.IsFinite(n):
                writer.WriteNumberValue(n);
                break;
            case decimal n:
                writer.WriteNumberValue(n);
                break;
            case Guid g:
                writer.WriteStringValue(g);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt);
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                break;
            case JsonElement { ValueKind: not JsonValueKind.Undefined } element:
                element.WriteTo(writer);
                break;
            case JsonElement:
                writer.WriteNullValue();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }
}
