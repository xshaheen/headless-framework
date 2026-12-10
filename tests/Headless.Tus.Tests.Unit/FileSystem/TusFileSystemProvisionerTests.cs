// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;

namespace Tests.FileSystem;

public sealed class TusFileSystemProvisionerTests : TestBase
{
    private readonly string _parent = Directory.CreateTempSubdirectory("headless-tus-provision-").FullName;

    private string _Root => Path.Combine(_parent, "uploads");

    protected override async ValueTask DisposeAsyncCore()
    {
        Directory.Delete(_parent, recursive: true);
        await base.DisposeAsyncCore();
    }

    private TusFileSystemProvisioner _Provisioner(bool restrict = true) =>
        new(new TusFileSystemStoreOptions { BaseDirectoryPath = _Root, RestrictDirectoryAccess = restrict });

    [Fact]
    public async Task should_create_the_folder_readable_only_by_the_hosts_account()
    {
        // when
        await _Provisioner().ProvisionAsync(AbortToken);

        // then
        Directory.Exists(_Root).Should().BeTrue();

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(_Root)
                .Should()
                .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task should_restrict_a_folder_that_already_existed_and_leave_it_alone_when_asked_to()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows."); // skip: unix-file-modes

            return;
        }

        // given - a folder others can read
        const UnixFileMode open =
            UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead
            | UnixFileMode.OtherExecute;
        Directory.CreateDirectory(_Root, open);
        // CreateDirectory applies the process umask to the mode it is given, so set the mode the test starts from
        File.SetUnixFileMode(_Root, open);

        // when - provisioned without the restriction
        await _Provisioner(restrict: false).ProvisionAsync(AbortToken);

        // then - its mode is left alone
        File.GetUnixFileMode(_Root).Should().Be(open);

        // when - provisioned with it
        await _Provisioner().ProvisionAsync(AbortToken);

        // then
        File.GetUnixFileMode(_Root)
            .Should()
            .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task should_fail_the_check_of_a_missing_folder_with_the_command_that_creates_it()
    {
        // when
        var act = () => _Provisioner().VerifyAsync(AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*resources provision -k TusDirectory*");
    }

    [Fact]
    public async Task should_pass_the_check_of_a_writable_folder_and_leave_nothing_in_it()
    {
        // given
        await _Provisioner().ProvisionAsync(AbortToken);

        // when
        await _Provisioner().VerifyAsync(AbortToken);

        // then
        Directory.EnumerateFileSystemEntries(_Root).Should().BeEmpty();
    }

    [Fact]
    public async Task should_purge_the_folders_content_and_keep_the_folder()
    {
        // given - an upload and a tenant folder
        await _Provisioner().ProvisionAsync(AbortToken);
        await File.WriteAllTextAsync(Path.Combine(_Root, "abc"), "data", AbortToken);
        Directory.CreateDirectory(Path.Combine(_Root, ".tenants", "acme"));

        // when
        await _Provisioner().PurgeAsync(AbortToken);

        // then
        Directory.Exists(_Root).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(_Root).Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_the_folder_and_report_it_missing()
    {
        // given
        await _Provisioner().ProvisionAsync(AbortToken);
        await File.WriteAllTextAsync(Path.Combine(_Root, "abc"), "data", AbortToken);

        // when
        await _Provisioner().DeleteAsync(AbortToken);
        var status = await _Provisioner().GetStatusAsync(AbortToken);

        // then
        Directory.Exists(_Root).Should().BeFalse();
        status.Should().Contain(KeyValuePair.Create("folder", "missing"));
        status.Should().Contain(KeyValuePair.Create("path", _Root));
    }
}
