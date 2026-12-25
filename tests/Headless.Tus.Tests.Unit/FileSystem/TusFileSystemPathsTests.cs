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
    public void should_delete_nothing_in_a_folder_that_does_not_exist()
    {
        // when - a tenant's folder appears with its first upload, so a delete may come before it
        var delete = () => TusFileSystemPaths.DeleteUpload(Path.Combine(_root.FullName, "missing"), "upload");

        // then
        delete.Should().NotThrow();
    }
}
