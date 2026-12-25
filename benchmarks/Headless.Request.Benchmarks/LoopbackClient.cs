// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Headless.Request.Benchmarks;

/// <summary>
/// One keep-alive connection that sends prepared bytes and reads into a fixed buffer, so the client adds nothing to
/// the allocations measured for the whole process.
/// </summary>
internal sealed class LoopbackClient : IDisposable
{
    private const string _Json = """{"customerName":"Contoso Trading","amount":1250.75,"tags":["priority","export"]}""";

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly byte[] _buffer = new byte[16 * 1024];

    public LoopbackClient(int port)
    {
        _socket.NoDelay = true;
        _socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
    }

    public static byte[] Post(string path, string? token, string? idempotencyKey = null)
    {
        var authorization = token is null ? "" : $"Authorization: Bearer {token}\r\n";
        var key = idempotencyKey is null ? "" : $"Idempotency-Key: {idempotencyKey}\r\n";

        return Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: localhost\r\nAccept: application/json\r\n{authorization}{key}Content-Type: application/json\r\nContent-Length: {_Json.Length}\r\n\r\n{_Json}"
        );
    }

    public void Send(byte[] request)
    {
        _socket.Send(request);

        var length = 0;
        var end = -1;

        while (end < 0 || length < end)
        {
            var read = _socket.Receive(_buffer.AsSpan(length));

            if (read == 0)
            {
                throw new InvalidOperationException("The server closed the connection.");
            }

            length += read;
            end = _FindEnd(_buffer.AsSpan(0, length));
        }

        if (!_buffer.AsSpan().StartsWith("HTTP/1.1 200"u8))
        {
            throw new InvalidOperationException(Encoding.ASCII.GetString(_buffer, 0, length));
        }
    }

    public void Dispose()
    {
        _socket.Dispose();
    }

    private static int _FindEnd(ReadOnlySpan<byte> response)
    {
        var headers = response.IndexOf("\r\n\r\n"u8);

        if (headers < 0)
        {
            return -1;
        }

        var lengthHeader = response[..headers].IndexOf("Content-Length: "u8);

        if (lengthHeader >= 0)
        {
            _ = Utf8Parser.TryParse(response[(lengthHeader + 16)..], out int bodyLength, out _);

            return headers + 4 + bodyLength;
        }

        return response.EndsWith("\r\n0\r\n\r\n"u8) ? response.Length : -1;
    }
}
