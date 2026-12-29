// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IoTests
{
    [Fact]
    public void can_read_and_write_and_seek()
    {
        using var stream = new MemoryStream();

        Argument.CanRead(stream);
        Argument.CanWrite(stream);
        Argument.CanSeek(stream);
    }

    [Fact]
    public void should_throw_for_invalid_stream_state_and_capabilities()
    {
        using var stream = new MemoryStream();
        stream.Write([0x01]);
        stream.Position = 1;

        ((Action)(() => Argument.IsAtStartPosition(stream)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The stream argument \"stream\" of type <MemoryStream must be at the starting position. (Actual Position 1) (Parameter 'stream')"
            );

        using var nonReadable = new NonReadableStream();
        ((Action)(() => Argument.CanRead(nonReadable)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "Stream \"nonReadable\" (NonReadableStream) doesn't support reading. (Parameter 'nonReadable')"
            );

        using var nonWritable = new MemoryStream([], writable: false);
        ((Action)(() => Argument.CanWrite(nonWritable)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("Stream \"nonWritable\" (MemoryStream) doesn't support writing. (Parameter 'nonWritable')");

        using var nonSeekable = new NonSeekableStream();
        ((Action)(() => Argument.CanSeek(nonSeekable)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "Stream \"nonSeekable\" (NonSeekableStream) doesn't support seeking. (Parameter 'nonSeekable')"
            );

        ((Action)(() => Argument.IsAtStartPosition(nonSeekable)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithParameterName("nonSeekable");
    }

    [Fact]
    public void should_throw_argument_null_exception_when_stream_guards_receive_null()
    {
        Stream? stream = null;

        ((Action)(() => Argument.CanRead(stream!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(stream));
        ((Action)(() => Argument.CanWrite(stream!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(stream));
        ((Action)(() => Argument.CanSeek(stream!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(stream));
        ((Action)(() => Argument.IsAtStartPosition(stream!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(stream));
    }

    [Fact]
    public void should_return_path_when_file_or_directory_exists()
    {
        var filePath = typeof(IoTests).Assembly.Location;
        var directoryPath = Path.GetTempPath();

        Argument.FileExists(filePath).Should().Be(filePath);
        Argument.DirectoryExists(directoryPath).Should().Be(directoryPath);
    }

    [Fact]
    public void should_throw_when_file_does_not_exist()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "nonexistent.txt");
        const string customMessage = "Custom file not found message";

        ((Action)(() => Argument.FileExists(path)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"The file \"path\" at path \"{path}\" does not exist. (Parameter 'path')");

        ((Action)(() => Argument.FileExists(path, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'path')");
    }

    [Fact]
    public void should_throw_when_directory_does_not_exist()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "nonexistent");
        const string customMessage = "Custom directory not found message";

        ((Action)(() => Argument.DirectoryExists(path)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"The directory \"path\" at path \"{path}\" does not exist. (Parameter 'path')");

        ((Action)(() => Argument.DirectoryExists(path, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'path')");
    }

    [Fact]
    public void should_throw_for_null_path_when_file_or_directory_exists()
    {
        const string? path = null;

        ((Action)(() => Argument.FileExists(path)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("path");
        ((Action)(() => Argument.DirectoryExists(path)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("path");
    }

    [Fact]
    public void should_throw_for_empty_path_when_file_or_directory_exists()
    {
        const string path = "";

        ((Action)(() => Argument.FileExists(path)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithParameterName("path");
        ((Action)(() => Argument.DirectoryExists(path)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithParameterName("path");
    }

    private sealed class NonReadableStream : MemoryStream
    {
        public override bool CanRead => false;
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
