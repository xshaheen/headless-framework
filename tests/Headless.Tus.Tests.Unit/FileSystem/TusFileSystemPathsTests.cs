// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus.Internal;

namespace Tests.FileSystem;

public sealed class TusFileSystemPathsTests : TestBase
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("headless-tus-fs-paths-");

    protected override ValueTask DisposeAsyncCore()
    {
        _root.Delete(recursive: true);

        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_leave_a_sidecar_only_beside_an_upload_that_still_exists(bool exists)
    {
        // given - an upload, or one a delete removed after its writer had found it
        if (exists)
        {
            await File.WriteAllTextAsync(Path.Combine(_root.FullName, "upload"), "abc", AbortToken);
        }

        // when
        var written = await TusFileSystemPaths.TryWriteSidecarAsync(
            _root.FullName,
            "upload",
            TusFileSystemPaths.RetentionExtension,
            "text",
            AbortToken
        );

        // then
        string[] expected = exists ? ["upload", "upload.retention"] : [];
        written.Should().Be(exists);
        _root.EnumerateFiles().Select(static file => file.Name).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task should_leave_no_temporary_file_when_a_write_fails()
    {
        // given - an upload, and a folder where its sidecar goes, which the written temporary file cannot replace
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "upload"), "abc", AbortToken);
        _root.CreateSubdirectory("upload.retention");

        // when
        var write = () =>
            TusFileSystemPaths.TryWriteSidecarAsync(
                _root.FullName,
                "upload",
                TusFileSystemPaths.RetentionExtension,
                "text",
                AbortToken
            );

        // then
        await write.Should().ThrowAsync<Exception>();
        _root.EnumerateFiles().Select(static file => file.Name).Should().Equal("upload");
    }

    [Fact]
    public void should_not_call_an_upload_deleted_when_the_file_system_cannot_tell()
    {
        // given - a name too long to look up, which File.Exists answers like a missing file
        var fileId = new string('0', 300);
        File.Exists(Path.Combine(_root.FullName, fileId)).Should().BeFalse();

        // when
        var ask = () => TusFileSystemPaths.IsDeleted(_root.FullName, fileId);

        // then
        ask.Should().Throw<IOException>().Which.Should().NotBeOfType<FileNotFoundException>();
    }
}
