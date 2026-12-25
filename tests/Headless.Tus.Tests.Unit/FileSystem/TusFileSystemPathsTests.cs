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
    public async Task should_keep_the_commitment_to_a_removal_whose_data_file_is_already_gone()
    {
        // given - what a running delete has not removed yet
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "upload.metadata"), "", AbortToken);

        // when
        var written = await TusFileSystemPaths.TryWriteSidecarAsync(
            _root.FullName,
            "upload",
            TusFileSystemPaths.RemovingExtension,
            "deleted",
            AbortToken
        );

        // then - should that delete stop, a pass still finds the upload
        written.Should().BeFalse();
        _root
            .EnumerateFiles()
            .Select(static file => file.Name)
            .Should()
            .BeEquivalentTo("upload.metadata", "upload.removing");
    }

    [Fact]
    public async Task should_leave_no_temporary_file_when_a_write_is_cancelled()
    {
        // given
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "upload"), "abc", AbortToken);

        // when
        var write = () =>
            TusFileSystemPaths.TryWriteSidecarAsync(
                _root.FullName,
                "upload",
                TusFileSystemPaths.RetentionExtension,
                "text",
                new CancellationToken(canceled: true)
            );

        // then
        await write.Should().ThrowAsync<OperationCanceledException>();
        _root.EnumerateFiles().Select(static file => file.Name).Should().Equal("upload");
    }

    [Fact]
    public async Task should_delete_no_file_of_an_upload_whose_id_differs_by_case()
    {
        // given
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "upload.metadata"), "", AbortToken);
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "UPLOAD.retention"), "", AbortToken);

        // when
        TusFileSystemPaths.DeleteUpload(_root.FullName, "upload");

        // then
        _root.EnumerateFiles().Select(static file => file.Name).Should().Equal("UPLOAD.retention");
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
