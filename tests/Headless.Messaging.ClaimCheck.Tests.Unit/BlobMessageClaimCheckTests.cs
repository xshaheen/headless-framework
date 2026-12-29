// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Blobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// The blob claim check: where it writes each body, what it reads back, and the publishes it refuses because their
/// body would have to outlive the retention.
/// </summary>
public sealed class BlobMessageClaimCheckTests : TestBase
{
    private static readonly byte[] _Body = Encoding.UTF8.GetBytes("""{"id":"order-1"}""");

    private readonly ClaimCheckTestKit _kit = new();

    [Fact]
    public async Task should_write_each_body_under_the_claim_prefix_and_the_message_name()
    {
        // given
        var claimCheck = _kit.ClaimCheck();

        // when
        var location = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);

        // then
        location.Should().MatchRegex("^claims/headless-claim-check/orders\\.created/[0-9a-f]{32}$");
        var (container, path) = _kit.Storage.Keys.Should().ContainSingle().Subject;
        container.Should().Be(ClaimCheckTestKit.Container);
        location.Should().Be($"{container}/{path}");
        _kit.Storage.Content(container, path).Should().Equal(_Body);
    }

    [Fact]
    public async Task should_write_a_name_a_blob_key_cannot_carry_under_its_hash()
    {
        // given
        const string name = "commandes/créées";
        var claimCheck = _kit.ClaimCheck();

        // when
        var location = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(name), _Body, AbortToken);

        // then
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        location.Should().StartWith($"claims/headless-claim-check/{hash}/");
    }

    [Fact]
    public async Task should_write_two_bodies_of_one_message_id_to_two_blobs()
    {
        // given
        var claimCheck = _kit.ClaimCheck();

        // when
        var first = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);
        var second = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);

        // then
        first.Should().NotBe(second);
        _kit.Storage.Keys.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_read_back_the_body_it_stored_and_nothing_once_the_blob_is_gone()
    {
        // given
        var claimCheck = _kit.ClaimCheck();
        var location = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);

        // when
        var read = await claimCheck.ReadAsync("orders.created", location, AbortToken);
        var exists = await claimCheck.ExistsAsync("orders.created", location, AbortToken);
        await _kit.Storage.DeleteAsync(_Locate(location), AbortToken);
        var readAfterDelete = await claimCheck.ReadAsync("orders.created", location, AbortToken);
        var existsAfterDelete = await claimCheck.ExistsAsync("orders.created", location, AbortToken);

        // then
        read.Should().Equal(_Body);
        exists.Should().BeTrue();
        readAfterDelete.Should().BeNull();
        existsAfterDelete.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_a_body_in_another_container_as_unavailable_so_it_is_retried()
    {
        // given
        var claimCheck = _kit.ClaimCheck();
        var location = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);
        var elsewhere = "other" + location[ClaimCheckTestKit.Container.Length..];

        // when
        var read = async () => await claimCheck.ReadAsync("orders.created", elsewhere, AbortToken);

        // then
        (await read.Should().ThrowAsync<MessageClaimCheckUnavailableException>())
            .Which.Message.Should()
            .Contain("'other'")
            .And.Contain($"'{ClaimCheckTestKit.Container}'");
    }

    [Theory]
    [InlineData("claims/headless-claim-check/orders.shipped/0190a1b2c3d4e5f60718293a4b5c6d7e")]
    [InlineData("claims/headless-claim-check/orders.created/../orders.shipped/0190a1b2c3d4e5f60718293a4b5c6d7e")]
    [InlineData("claims/somewhere/else")]
    [InlineData("claims")]
    public async Task should_refuse_a_location_outside_the_message_folder(string location)
    {
        // given
        var claimCheck = _kit.ClaimCheck();

        // when
        var read = async () => await claimCheck.ReadAsync("orders.created", location, AbortToken);

        // then
        await read.Should().ThrowAsync<MessageClaimCheckException>();
    }

    [Fact]
    public async Task should_store_in_the_unscoped_store_when_the_registered_one_is_tenant_scoped()
    {
        // given
        await using var scoped = new ScopedBlobStorage(_kit.Storage);
        _kit.Services.AddSingleton<IBlobStorage>(scoped);
        var claimCheck = _kit.ClaimCheck(_kit.Provider(registerStorage: false));

        // when
        await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);

        // then
        _kit.Storage.Keys.Should().ContainSingle();
    }

    [Fact]
    public async Task should_store_and_read_unscoped_over_a_tenant_scoped_blob_storage_with_path_prefix()
    {
        // given: a real tenant-scoped blob store using PathPrefix
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddHeadlessBlobs(blobs =>
            blobs.RegisterDefaultProvider(services => services.AddSingleton<IBlobStorage>(_kit.Storage))
        );
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Blobs(blobs =>
                blobs.ScopeByTenant(options => options.Strategy = TenantBlobScopingStrategy.PathPrefix)
            )
        );
        await using var provider = builder.Services.BuildServiceProvider();
        var scopedStorage = provider.GetRequiredService<IBlobStorage>();
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        var claimCheck = _kit.ClaimCheck(provider);

        // sanity: direct access through the registered store fails closed without a tenant
        scopedStorage.Should().BeAssignableTo<IScopedBlobStorage>();
        var unscopedDirect = () =>
            scopedStorage.ExistsAsync(new BlobLocation(ClaimCheckTestKit.Container, "probe"), AbortToken).AsTask();
        await unscopedDirect.Should().ThrowAsync<MissingTenantContextException>();

        // when: stored under tenant-a, read under tenant-b, and checked with no ambient tenant
        string location;
        using (currentTenant.Change("tenant-a"))
        {
            location = await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);
        }

        byte[]? readUnderOtherTenant;
        using (currentTenant.Change("tenant-b"))
        {
            readUnderOtherTenant = await claimCheck.ReadAsync("orders.created", location, AbortToken);
        }

        var existsWithoutTenant = await claimCheck.ExistsAsync("orders.created", location, AbortToken);

        // then: the claim check unwrapped the store, so no tenant prefix was added and every caller reads the same blob
        readUnderOtherTenant.Should().Equal(_Body);
        existsWithoutTenant.Should().BeTrue();
        var (container, path) = _kit.Storage.Keys.Should().ContainSingle().Subject;
        container.Should().Be(ClaimCheckTestKit.Container);
        path.Should().StartWith("headless-claim-check/orders.created/").And.NotContain("tenant-a");
    }

    [Fact]
    public async Task should_store_in_the_keyed_store_the_options_name()
    {
        // given
        await using var unkeyed = new InMemoryBlobStorage();
        _kit.Services.AddSingleton<IBlobStorage>(unkeyed);
        _kit.Services.AddKeyedSingleton<IBlobStorage>("claims-store", _kit.Storage);
        _kit.Options.StorageKey = "claims-store";
        var claimCheck = _kit.ClaimCheck(_kit.Provider(registerStorage: false));

        // when
        await claimCheck.StoreAsync(ClaimCheckTestKit.StoreContext(), _Body, AbortToken);

        // then
        _kit.Storage.Keys.Should().ContainSingle();
        unkeyed.Keys.Should().BeEmpty();
    }

    // Retention 40 days against a 15-day replay window leaves 25 days for a delay or a scheduled time.
    [Theory]
    [InlineData(25, true)]
    [InlineData(26, false)]
    public async Task should_refuse_a_publish_due_so_late_its_body_would_outlive_the_retention(
        int dueInDays,
        bool accepted
    )
    {
        // given
        var claimCheck = _kit.ClaimCheck();
        var context = ClaimCheckTestKit.StoreContext(notBefore: _kit.Clock.GetUtcNow().AddDays(dueInDays));

        // when
        var store = async () => await claimCheck.StoreAsync(context, _Body, AbortToken);

        // then
        if (accepted)
        {
            await store.Should().NotThrowAsync();
            _kit.Storage.Keys.Should().ContainSingle();
        }
        else
        {
            (await store.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Retention");
            _kit.Storage.Keys.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(int.MaxValue)]
    public async Task should_read_body_when_download_reports_negative_or_over_array_max_content_length(
        long reportedLength
    )
    {
        // given
        var storage = Substitute.For<IBlobStorage>();
        storage
            .OpenReadStreamAsync(Arg.Any<BlobLocation>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ValueTask.FromResult<BlobDownloadResult?>(
                    new BlobDownloadResult(
                        new MemoryStream(_Body, writable: false),
                        "body",
                        ContentLength: reportedLength
                    )
                )
            );
        _kit.Services.AddSingleton(storage);
        var claimCheck = _kit.ClaimCheck(_kit.Provider(registerStorage: false));
        const string location = "claims/headless-claim-check/orders.created/0190a1b2c3d4e5f60718293a4b5c6d7e";

        // when
        var read = await claimCheck.ReadAsync("orders.created", location, AbortToken);

        // then
        read.Should().Equal(_Body);
    }

    [Fact]
    public async Task should_refuse_delayed_publish_with_invalid_operation_instead_of_overflow_when_window_is_near_max_value()
    {
        // given
        _kit.Messaging.FailedMessageRetention = TimeSpan.MaxValue - TimeSpan.FromDays(1);
        _kit.Options.Retention = TimeSpan.MaxValue;
        var claimCheck = _kit.ClaimCheck();
        var context = ClaimCheckTestKit.StoreContext(notBefore: _kit.Clock.GetUtcNow().AddDays(2));

        // when
        var store = async () => await claimCheck.StoreAsync(context, _Body, AbortToken);

        // then
        (await store.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Retention");
        _kit.Storage.Keys.Should().BeEmpty();
    }

    private static BlobLocation _Locate(string location)
    {
        var slash = location.IndexOf('/', StringComparison.Ordinal);
        return new BlobLocation(location[..slash], location[(slash + 1)..]);
    }
}
