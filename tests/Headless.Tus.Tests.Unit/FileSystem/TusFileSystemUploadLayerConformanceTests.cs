// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.FileSystem;

/// <summary>
/// Registers the file-system store for the upload endpoint scenarios the way an application does, through
/// <c>UseFileSystem</c>, over a folder of its own that the scenario's provisioning step creates.
/// </summary>
internal sealed class TusFileSystemUploadLayerBackend : ITusUploadLayerConformanceBackend
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"headless-tus-fs-{Guid.NewGuid():N}");

    // tusdotnet's disk store keeps the metadata in a file and sets no limit of its own, so this is a length a
    // client can still send in one request's headers on a server with default limits.
    public int MaxMetadataLength => 16 * 1024;

    public void ConfigureServices(IServiceCollection services) { }

    public void UseStore(HeadlessTusSetupBuilder tus)
    {
        tus.UseFileSystem(options => options.BaseDirectoryPath = _root);
    }

    public Task<IReadOnlyList<string>> ListStoredNamesAsync(CancellationToken cancellationToken)
    {
        // Named from the folder above the root, with '/' separators, as an object store names a key under a prefix.
        var parent = Path.GetDirectoryName(_root)!;
        IReadOnlyList<string> names = Directory.Exists(_root)
            ?
            [
                .. Directory
                    .EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(parent, path).Replace('\\', '/')),
            ]
            : [];

        return Task.FromResult(names);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        return ValueTask.CompletedTask;
    }
}

// The shared upload endpoint scenarios over the file-system store an application registers through UseFileSystem.

public sealed class TusFileSystemUploadLayerConformanceTests()
    : TusUploadLayerConformanceTestsBase(() => new TusFileSystemUploadLayerBackend())
{
    [Fact]
    public override Task should_answer_not_found_to_another_owner_and_leave_the_upload_untouched() =>
        base.should_answer_not_found_to_another_owner_and_leave_the_upload_untouched();

    [Fact]
    public override Task should_give_the_application_the_creators_finished_upload_and_nothing_to_another_owner() =>
        base.should_give_the_application_the_creators_finished_upload_and_nothing_to_another_owner();

    [Fact]
    public override Task should_give_a_request_with_no_tenant_nothing_when_uploads_are_scoped_by_tenant() =>
        base.should_give_a_request_with_no_tenant_nothing_when_uploads_are_scoped_by_tenant();

    [Fact]
    public override Task should_refuse_a_clients_delete_of_a_finished_upload_and_leave_nothing_once_the_application_deletes_it() =>
        base.should_refuse_a_clients_delete_of_a_finished_upload_and_leave_nothing_once_the_application_deletes_it();

    [Fact]
    public override Task should_refuse_a_clients_delete_of_an_upload_that_finished_after_the_request_first_read_it() =>
        base.should_refuse_a_clients_delete_of_an_upload_that_finished_after_the_request_first_read_it();

    [Fact]
    public override Task should_find_an_upload_that_finished_after_the_same_request_first_looked_it_up() =>
        base.should_find_an_upload_that_finished_after_the_same_request_first_looked_it_up();

    [Fact]
    public override Task should_keep_an_upload_that_finished_while_a_refused_write_to_it_was_waiting() =>
        base.should_keep_an_upload_that_finished_while_a_refused_write_to_it_was_waiting();

    [Fact]
    public override Task should_keep_the_bytes_another_write_stored_while_a_refused_write_to_it_was_waiting() =>
        base.should_keep_the_bytes_another_write_stored_while_a_refused_write_to_it_was_waiting();

    [Fact]
    public override Task should_keep_each_tenants_uploads_from_the_other_when_uploads_are_scoped_by_tenant() =>
        base.should_keep_each_tenants_uploads_from_the_other_when_uploads_are_scoped_by_tenant();

    [Fact]
    public override Task should_read_and_delete_a_tenants_finished_upload_after_its_tenant_scope_ended() =>
        base.should_read_and_delete_a_tenants_finished_upload_after_its_tenant_scope_ended();

    [Fact]
    public override Task should_return_the_clients_metadata_unchanged_and_without_the_servers_entries() =>
        base.should_return_the_clients_metadata_unchanged_and_without_the_servers_entries();

    [Fact]
    public override Task should_keep_metadata_that_fills_the_stores_limit_until_the_upload_finishes() =>
        base.should_keep_metadata_that_fills_the_stores_limit_until_the_upload_finishes();

    [Fact]
    public override Task should_remove_a_tenants_finished_upload_after_its_deadline_unless_the_application_kept_it() =>
        base.should_remove_a_tenants_finished_upload_after_its_deadline_unless_the_application_kept_it();
}
