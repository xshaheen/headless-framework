// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class FileHelperTests : TestBase
{
    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("..\\escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("a../escape.txt")]
    [InlineData("a..\\escape.txt")]
    [InlineData("   ")]
    public async Task save_to_local_file_rejects_path_traversal_names(string maliciousName)
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new MemoryStream("data"u8.ToArray());

            var act = async () => await stream.SaveToLocalFileAsync(maliciousName, directory, AbortToken);

            await act.Should().ThrowAsync<ArgumentException>();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_writes_a_safe_name()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new MemoryStream("data"u8.ToArray());

            await stream.SaveToLocalFileAsync("safe.txt", directory, AbortToken);

            var savedPath = Path.Combine(directory, "safe.txt");
            File.Exists(savedPath).Should().BeTrue();
            (await File.ReadAllTextAsync(savedPath, AbortToken)).Should().Be("data");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_batch_enumerates_single_pass_sequence_once()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var first = new MemoryStream("one"u8.ToArray());
            await using var second = new MemoryStream("two"u8.ToArray());
            var enumerations = 0;

            IEnumerable<(Stream BlobStream, string BlobName)> singlePass()
            {
                enumerations++;
                if (enumerations > 1)
                {
                    yield break;
                }

                yield return (first, "one.txt");
                yield return (second, "two.txt");
            }

            var failures = await singlePass().SaveToLocalFileAsync(directory, AbortToken);

            enumerations.Should().Be(1);
            failures.Should().HaveCount(2).And.AllSatisfy(f => f.Should().BeNull());
            (await File.ReadAllTextAsync(Path.Combine(directory, "one.txt"), AbortToken)).Should().Be("one");
            (await File.ReadAllTextAsync(Path.Combine(directory, "two.txt"), AbortToken)).Should().Be("two");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task save_to_local_file_writes_the_whole_content(bool seekable)
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var content = new MemoryStream("data"u8.ToArray());
            // A caller that sniffed the header leaves a seekable stream mid-way; a network stream cannot rewind.
            content.Position = seekable ? 2 : 0;
            await using Stream stream = seekable ? content : new NonSeekableStream(content);

            await stream.SaveToLocalFileAsync("safe.txt", directory, AbortToken);

            (await File.ReadAllTextAsync(Path.Combine(directory, "safe.txt"), AbortToken)).Should().Be("data");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_does_not_retry_non_seekable_stream_after_io_failure()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new FaultingStream("hello world"u8.ToArray(), canSeek: false, failAfterBytes: 5);

            var act = async () => await stream.SaveToLocalFileAsync("target.txt", directory, AbortToken);

            await act.Should().ThrowAsync<IOException>();
            stream.ReadAttempts.Should().Be(1);
            Directory.GetFiles(directory).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_keeps_existing_file_when_non_seekable_stream_fails()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            Directory.CreateDirectory(directory);
            var targetPath = Path.Combine(directory, "target.txt");
            await File.WriteAllTextAsync(targetPath, "original content", AbortToken);

            await using var stream = new FaultingStream(
                "replacement data"u8.ToArray(),
                canSeek: false,
                failAfterBytes: 5
            );

            var act = async () => await stream.SaveToLocalFileAsync("target.txt", directory, AbortToken);

            await act.Should().ThrowAsync<IOException>();
            stream.ReadAttempts.Should().Be(1);
            (await File.ReadAllTextAsync(targetPath, AbortToken)).Should().Be("original content");
            Directory.GetFiles(directory).Should().ContainSingle().Which.Should().Be(targetPath);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_retries_seekable_stream_after_transient_io_failure()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new FaultingStream("hello world"u8.ToArray(), canSeek: true, failAfterBytes: 5);

            await stream.SaveToLocalFileAsync("target.txt", directory, AbortToken);

            var targetPath = Path.Combine(directory, "target.txt");
            stream.ReadAttempts.Should().Be(2);
            (await File.ReadAllTextAsync(targetPath, AbortToken)).Should().Be("hello world");
            Directory.GetFiles(directory).Should().ContainSingle().Which.Should().Be(targetPath);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_keeps_existing_file_when_cancelled_mid_copy()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            Directory.CreateDirectory(directory);
            var targetPath = Path.Combine(directory, "target.txt");
            await File.WriteAllTextAsync(targetPath, "original content", AbortToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            await using var stream = new FaultingStream(
                "replacement data"u8.ToArray(),
                canSeek: true,
                failAfterBytes: 5,
                failuresRemaining: 0,
                onChunkRead: cts.Cancel
            );

            var act = async () => await stream.SaveToLocalFileAsync("target.txt", directory, cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            (await File.ReadAllTextAsync(targetPath, AbortToken)).Should().Be("original content");
            Directory.GetFiles(directory).Should().ContainSingle().Which.Should().Be(targetPath);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_does_not_retry_size_limited_stream_overflow()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var inner = new MemoryStream("0123456789"u8.ToArray());
            await using var limited = new SizeLimitedReadStream(inner, maximumBytes: 4);
            await using var stream = new CountingReadStream(limited);

            var act = async () => await stream.SaveToLocalFileAsync("limited.txt", directory, AbortToken);

            await act.Should().ThrowAsync<StreamSizeLimitExceededException>();
            stream.ReadCalls.Should().Be(1);
            Directory.GetFiles(directory).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_does_not_retry_derived_io_exception_on_seekable_stream()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new FaultingStream(
                "hello world"u8.ToArray(),
                canSeek: true,
                failAfterBytes: 5,
                failuresRemaining: 4,
                exceptionFactory: static () => new EndOfStreamException("Unexpected EOF.")
            );

            var act = async () => await stream.SaveToLocalFileAsync("target.txt", directory, AbortToken);

            await act.Should().ThrowAsync<EndOfStreamException>();
            stream.ReadAttempts.Should().Be(1);
            Directory.GetFiles(directory).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_replaces_longer_existing_file_with_exact_new_content()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            Directory.CreateDirectory(directory);
            var targetPath = Path.Combine(directory, "target.txt");
            await File.WriteAllTextAsync(targetPath, "a much longer previous file payload", AbortToken);

            await using var stream = new MemoryStream("short"u8.ToArray());

            await stream.SaveToLocalFileAsync("target.txt", directory, AbortToken);

            (await File.ReadAllTextAsync(targetPath, AbortToken)).Should().Be("short");
            Directory.GetFiles(directory).Should().ContainSingle().Which.Should().Be(targetPath);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("sub/")]
    [InlineData("sub\\")]
    [InlineData("a/b/")]
    [InlineData(".")]
    [InlineData("sub/.")]
    [InlineData("sub\\.")]
    public async Task save_to_local_file_rejects_names_that_name_a_directory(string directoryName)
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var stream = new MemoryStream("data"u8.ToArray());

            var act = async () => await stream.SaveToLocalFileAsync(directoryName, directory, AbortToken);

            var exception = await act.Should().ThrowAsync<ArgumentException>();
            exception.Which.ParamName.Should().Be("blobName");
            Directory.Exists(directory).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_creates_nested_parent_directory_for_single_and_batch()
    {
        var singleDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var batchDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var singleStream = new MemoryStream("single-data"u8.ToArray());
            await singleStream.SaveToLocalFileAsync("sub/file.txt", singleDirectory, AbortToken);

            var singlePath = Path.Combine(singleDirectory, "sub", "file.txt");
            (await File.ReadAllTextAsync(singlePath, AbortToken)).Should().Be("single-data");

            await using var batchStream = new MemoryStream("batch-data"u8.ToArray());
            (Stream, string)[] blobs = [(batchStream, "sub/file.txt")];

            var failures = await blobs.SaveToLocalFileAsync(batchDirectory, AbortToken);

            failures.Should().ContainSingle().Which.Should().BeNull();
            var batchPath = Path.Combine(batchDirectory, "sub", "file.txt");
            (await File.ReadAllTextAsync(batchPath, AbortToken)).Should().Be("batch-data");
        }
        finally
        {
            if (Directory.Exists(singleDirectory))
            {
                Directory.Delete(singleDirectory, recursive: true);
            }

            if (Directory.Exists(batchDirectory))
            {
                Directory.Delete(batchDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_batch_validates_each_entry_and_saves_valid_ones()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await using var blankNameStream = new MemoryStream("blank"u8.ToArray());
            await using var nullNameStream = new MemoryStream("null-name"u8.ToArray());
            await using var goodStream = new MemoryStream("good"u8.ToArray());

            (Stream, string)[] blobs =
            [
                (blankNameStream, "   "),
                (nullNameStream, null!),
                (null!, "missing.txt"),
                (goodStream, "good.txt"),
            ];

            var failures = await blobs.SaveToLocalFileAsync(directory, AbortToken);

            failures.Should().HaveCount(4);
            failures[0].Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be("blobName");
            failures[1].Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("blobName");
            failures[2].Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("blobStream");
            failures[3].Should().BeNull();

            var savedPath = Path.Combine(directory, "good.txt");
            Directory.GetFiles(directory).Should().ContainSingle().Which.Should().Be(savedPath);
            (await File.ReadAllTextAsync(savedPath, AbortToken)).Should().Be("good");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_batch_returns_cancellation_per_entry_without_creating_files_or_subdirectories()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            await using var firstStream = new MemoryStream("first"u8.ToArray());
            await using var secondStream = new MemoryStream("second"u8.ToArray());

            (Stream, string)[] blobs = [(firstStream, "first.txt"), (secondStream, "sub/second.txt")];

            var failures = await blobs.SaveToLocalFileAsync(directory, cts.Token);

            failures.Should().HaveCount(2);
            failures.Should().AllBeAssignableTo<OperationCanceledException>();
            Directory.GetFiles(directory).Should().BeEmpty();
            Directory.GetDirectories(directory).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task save_to_local_file_does_not_create_directory_when_cancelled()
    {
        var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            await using var stream = new MemoryStream("data"u8.ToArray());

            var act = async () => await stream.SaveToLocalFileAsync("sub/file.txt", directory, cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            Directory.Exists(directory).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private sealed class FaultingStream(
        byte[] payload,
        bool canSeek,
        int failAfterBytes,
        int failuresRemaining = 1,
        Func<Exception>? exceptionFactory = null,
        Action? onChunkRead = null
    ) : Stream
    {
        private int _position;
        private int _failuresRemaining = failuresRemaining;
        private bool _attemptCounted;

        public int ReadAttempts { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => canSeek;

        public override bool CanWrite => false;

        public override long Length => canSeek ? payload.Length : throw new NotSupportedException();

        public override long Position
        {
            get => canSeek ? _position : throw new NotSupportedException();
            set
            {
                if (!canSeek)
                {
                    throw new NotSupportedException();
                }

                _position = checked((int)value);
                if (_position == 0)
                {
                    _attemptCounted = false;
                }
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return _ReadCore(buffer.AsSpan(offset, count));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return ValueTask.FromResult(_ReadCore(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!canSeek)
            {
                throw new NotSupportedException();
            }

            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => payload.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            _position = checked((int)next);
            if (_position == 0)
            {
                _attemptCounted = false;
            }

            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int _ReadCore(Span<byte> destination)
        {
            if (!_attemptCounted)
            {
                ReadAttempts++;
                _attemptCounted = true;
            }

            if (_failuresRemaining > 0 && _position >= failAfterBytes)
            {
                _failuresRemaining--;
                _attemptCounted = false;
                throw exceptionFactory?.Invoke() ?? new IOException("Transient read failure.");
            }

            if (_position >= payload.Length)
            {
                return 0;
            }

            var limit =
                (_failuresRemaining > 0 || onChunkRead is not null) && _position < failAfterBytes
                    ? failAfterBytes - _position
                    : payload.Length - _position;

            var count = Math.Min(destination.Length, limit);
            payload.AsSpan(_position, count).CopyTo(destination);
            _position += count;

            if (onChunkRead is not null && _position == failAfterBytes)
            {
                onChunkRead();
            }

            return count;
        }
    }

    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public int ReadCalls { get; private set; }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
