// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Headless.Testing.Tests;
using Headless.Tus.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Azure;

/// <summary>
/// Reading an upload through the real Azure SDK client, whose transport drops the response partway. The SDK resumes a
/// dropped download only while the blob has the ETag it started with, and a claim's renewal or a new removal deadline
/// changes the ETag during the read.
/// </summary>
public sealed class TusAzureContentStreamTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_read_the_rest_when_the_metadata_changed_and_the_connection_dropped(bool isAsync)
    {
        // given - a blob whose metadata is written once the read has begun, just before its connection drops
        using var blob = new FakeBlob(Faker.Random.Bytes(4000));
        blob.DropAfter(1500);
        await using var content = await _OpenAsync(blob);

        // when
        var read = await _ReadToEndAsync(content, isAsync);

        // then - it holds every byte once
        read.Should().Equal(blob.Content);
        content.Position.Should().Be(4000);
    }

    [Fact]
    public async Task should_go_on_for_as_long_as_each_reopened_download_brings_bytes()
    {
        // given - a slow reader: ten renewals, each followed by a dropped connection
        using var blob = new FakeBlob(Faker.Random.Bytes(4000));

        for (var i = 0; i < 10; i++)
        {
            blob.DropAfter(100);
        }

        await using var content = await _OpenAsync(blob);

        // when
        var read = await _ReadToEndAsync(content, isAsync: true);

        // then
        read.Should().Equal(blob.Content);
    }

    [Fact]
    public async Task should_stay_within_the_verified_bytes_when_it_reopens()
    {
        // given - a blob whose last 1,000 bytes wait for their checksum
        using var blob = new FakeBlob(Faker.Random.Bytes(4000));
        blob.DropAfter(1500);
        await using var content = await _OpenAsync(blob, verifiedOffset: 3000);

        // when
        var read = await _ReadToEndAsync(content, isAsync: true);

        // then
        content.Length.Should().Be(3000);
        read.Should().Equal(blob.Content[..3000]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_when_the_blob_has_another_length_by_then(bool isAsync)
    {
        // given - a blob another write replaces after the connection dropped
        using var blob = new FakeBlob(Faker.Random.Bytes(4000));
        blob.DropAfter(1500);
        await using var content = await _OpenAsync(blob);
        blob.Content = Faker.Random.Bytes(5000);

        // when
        var act = async () => await _ReadToEndAsync(content, isAsync);

        // then - bytes of two contents are never joined
        await act.Should().ThrowAsync<IOException>().WithMessage("*'file-1' changed*");
    }

    [Fact]
    public async Task should_give_up_when_reopened_downloads_keep_bringing_nothing()
    {
        // given - a blob whose every download drops before its first byte
        using var blob = new FakeBlob(Faker.Random.Bytes(4000));

        for (var i = 0; i < 20; i++)
        {
            blob.DropAfter(0);
        }

        await using var content = await _OpenAsync(blob);

        // when
        var act = async () => await _ReadToEndAsync(content, isAsync: true);

        // then - the first download, and three more
        (await act.Should().ThrowAsync<RequestFailedException>()).Which.Status.Should().Be(412);
        blob.Downloads.Should().Be(4);
    }

    [Fact]
    public async Task should_be_a_read_only_stream_that_cannot_seek()
    {
        // given
        using var blob = new FakeBlob(Faker.Random.Bytes(10));

        // when
        await using var content = await _OpenAsync(blob);

        // then
        content.CanRead.Should().BeTrue();
        content.CanSeek.Should().BeFalse();
        content.CanWrite.Should().BeFalse();
        content.Length.Should().Be(10);
        var write = () => content.Write([1], 0, 1);
        var seek = () => content.Seek(0, SeekOrigin.Begin);
        var move = () => content.Position = 1;
        var resize = () => content.SetLength(1);
        write.Should().Throw<NotSupportedException>();
        seek.Should().Throw<NotSupportedException>();
        move.Should().Throw<NotSupportedException>();
        resize.Should().Throw<NotSupportedException>();
    }

    private static async Task<Stream> _OpenAsync(FakeBlob blob, long? verifiedOffset = null)
    {
        var client = new BlobClient(
            new Uri("https://account.blob.core.windows.net/uploads/file-1"),
            new BlobClientOptions { Transport = new HttpClientTransport(blob) }
        );
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);

        if (verifiedOffset is { } offset)
        {
            metadata[TusAzureMetadata.VerifiedOffsetKey] = offset.ToString(CultureInfo.InvariantCulture);
        }

        var properties = BlobsModelFactory.BlobProperties(
            contentLength: blob.Content.Length,
            eTag: new ETag("\"1\""),
            metadata: metadata
        );
        var file = TusAzureFile.FromBlobProperties("file-1", "file-1", properties);

        return await new TusAzureFileWrapper(file, client, NullLogger.Instance).GetContentAsync(AbortToken);
    }

    private static async Task<byte[]> _ReadToEndAsync(Stream content, bool isAsync)
    {
        await using var read = new MemoryStream();

        if (isAsync)
        {
            await content.CopyToAsync(read, AbortToken);
        }
        else
        {
            // Copies through the synchronous overloads, which a parser given the stream may call.
            var buffer = new byte[700];
            int count;

#pragma warning disable CA1849 // The synchronous read is what this branch tests.
            while ((count = content.Read(buffer, 0, buffer.Length)) > 0)
#pragma warning restore CA1849
            {
                await read.WriteAsync(buffer.AsMemory(0, count), AbortToken);
            }
        }

        return read.ToArray();
    }

    /// <summary>One blob behind HTTP: it honors ranges and <c>If-Match</c>, and drops the responses it is told to.</summary>
    private sealed class FakeBlob(byte[] content) : HttpMessageHandler
    {
        private readonly Queue<int> _drops = new();
        private int _version = 1;

        public byte[] Content { get; set; } = content;

        /// <summary>The downloads the blob served, refused ones left out.</summary>
        public int Downloads { get; private set; }

        /// <summary>
        /// Has one more download, in the order of these calls, write the blob's metadata and drop its connection once
        /// it brought <paramref name="bytes"/>.
        /// </summary>
        public void DropAfter(int bytes)
        {
            _drops.Enqueue(bytes);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.IfMatch.SingleOrDefault() is { } match && !match.Equals(_ETag()))
            {
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent([]),
                    Headers = { { "x-ms-error-code", "ConditionNotMet" } },
                };
            }

            Downloads++;
            var range = _RangeOf(request);
            var from = (int)(range?.From ?? 0);
            var to = (int)Math.Min(range?.To ?? long.MaxValue, Content.Length - 1);
            Stream body = new MemoryStream(Content, from, to - from + 1, writable: false);

            if (_drops.TryDequeue(out var bytes))
            {
                body = new DroppedStream(body, bytes, () => _version++);
            }

            var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new StreamContent(body),
            };
            response.Headers.ETag = _ETag();
            response.Content.Headers.ContentLength = to - from + 1;
            response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;

            if (range is not null)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Content.Length);
            }

            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            return Task.FromResult(Send(request, cancellationToken));
        }

        private EntityTagHeaderValue _ETag()
        {
            return new EntityTagHeaderValue(string.Create(CultureInfo.InvariantCulture, $"\"{_version}\""));
        }

        private static RangeItemHeaderValue? _RangeOf(HttpRequestMessage request)
        {
            var value = request.Headers.TryGetValues("x-ms-range", out var values)
                ? values.Single()
                : request.Headers.Range?.ToString();

            return value is null ? null : RangeHeaderValue.Parse(value).Ranges.Single();
        }
    }

    /// <summary>Gives <paramref name="bytes"/> bytes of a response, then fails as a dropped connection does.</summary>
    private sealed class DroppedStream(Stream inner, int bytes, Action onDrop) : Stream
    {
        private int _left = bytes;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left == 0)
            {
                onDrop();

                throw new IOException("The connection was dropped.");
            }

            var read = inner.Read(buffer, offset, Math.Min(count, _left));
            _left -= read;

            return read;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
