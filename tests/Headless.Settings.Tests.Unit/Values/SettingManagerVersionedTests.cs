// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Settings;
using Headless.Settings.Resources;
using Headless.Testing.Tests;
using NSubstitute.ExceptionExtensions;
using Tests.Fakes;

namespace Tests.Values;

public sealed class SettingManagerVersionedTests : TestBase
{
    private readonly ISettingDefinitionManager _definitionManager = Substitute.For<ISettingDefinitionManager>();
    private readonly ISettingValueStore _store = Substitute.For<ISettingValueStore>();
    private readonly ISettingValueProviderManager _providerManager = Substitute.For<ISettingValueProviderManager>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly SettingManager _sut;
    private readonly ISettingEncryptionService _encryptionService = Substitute.For<ISettingEncryptionService>();

    public SettingManagerVersionedTests()
    {
        _definitionManager.FindAsync("App.Theme", AbortToken).Returns(new SettingDefinition("App.Theme"));

        _sut = new SettingManager(
            _definitionManager,
            _store,
            _providerManager,
            _encryptionService,
            new DefaultSettingErrorsDescriptor(),
            Substitute.For<IHostIdentityAccessor>(),
            Substitute.For<ICurrentTenant>(),
            _bus
        );
    }

    [Fact]
    public async Task should_refuse_a_stale_save_with_version_mismatch_and_announce_nothing()
    {
        // given
        _providerManager.Providers.Returns([new FakeStoreSettingValueProvider(_store)]);
        _store
            .SetAllVersionedAsync(Arg.Any<IReadOnlyDictionary<string, string?>>(), "Store", "t1", "stale", AbortToken)
            .ThrowsAsync(new DBConcurrencyException("changed"));

        // when
        var act = () =>
            _sut.SetVersionedAndCommitAsync(_Values("dark"), "Store", "t1", "stale", cancellationToken: AbortToken);

        // then
        var exception = (await act.Should().ThrowExactlyAsync<VersionMismatchException>()).Which;
        exception.Error.Code.Should().Be("g:setting_version_mismatch");
        await _bus.DidNotReceive()
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Any<SettingChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_announce_one_change_after_a_current_save()
    {
        // given
        _providerManager.Providers.Returns([new FakeStoreSettingValueProvider(_store)]);

        // when
        await _sut.SetVersionedAndCommitAsync(_Values("dark"), "Store", "t1", "current", cancellationToken: AbortToken);

        // then
        await _store
            .Received(1)
            .SetAllVersionedAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(x => x["App.Theme"] == "dark"),
                "Store",
                "t1",
                "current",
                AbortToken
            );
        await _bus.Received(1)
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Is<SettingChangedMessage>(x => x.SettingNames.SequenceEqual(new[] { "App.Theme" })),
                Arg.Any<PublishOptions>(),
                // Not the caller's token: a caller that stops waiting after the commit must not keep peers stale.
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_save_a_value_equal_to_the_inherited_one()
    {
        // given the level below already supplies "dark"
        var inherited = new FakeSettingValueProvider { Name = SettingValueProviderNames.Global };
        inherited.SetValue("App.Theme", "dark");
        _providerManager.Providers.Returns([new FakeStoreSettingValueProvider(_store), inherited]);

        // when
        await _sut.SetVersionedAndCommitAsync(_Values("dark"), "Store", "t1", "current", cancellationToken: AbortToken);

        // then
        await _store
            .Received(1)
            .SetAllVersionedAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(x => x["App.Theme"] == "dark"),
                "Store",
                "t1",
                "current",
                AbortToken
            );
    }

    [Theory]
    [InlineData("dark", "existing-ciphertext")]
    [InlineData("light", "new-ciphertext")]
    public async Task should_reuse_ciphertext_only_when_the_plaintext_is_unchanged(
        string requested,
        string expectedCiphertext
    )
    {
        var definition = new SettingDefinition("App.Theme", isEncrypted: true);
        _definitionManager.FindAsync("App.Theme", AbortToken).Returns(definition);
        _providerManager.Providers.Returns([new FakeStoreSettingValueProvider(_store)]);
        _store
            .GetAllVersionedAsync(Arg.Any<HashSet<string>>(), "Store", "t1", AbortToken)
            .Returns(new VersionedSettingValues([new SettingValue("App.Theme", "existing-ciphertext")], "current"));
        _encryptionService.DecryptAsync(definition, "existing-ciphertext", "Store", "t1", AbortToken).Returns("dark");
        _encryptionService.EncryptAsync(definition, "light", "Store", "t1", AbortToken).Returns("new-ciphertext");
        _store
            .SetAllVersionedAsync(Arg.Any<IReadOnlyDictionary<string, string?>>(), "Store", "t1", "current", AbortToken)
            .Returns("committed");

        var result = await _sut.SetVersionedAndCommitAsync(
            _Values(requested),
            "Store",
            "t1",
            "current",
            cancellationToken: AbortToken
        );

        result.Should().Be("committed");
        await _store
            .Received(1)
            .SetAllVersionedAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(values => values["App.Theme"] == expectedCiphertext),
                "Store",
                "t1",
                "current",
                AbortToken
            );
        if (string.Equals(requested, "dark", StringComparison.Ordinal))
        {
            await _encryptionService
                .DidNotReceive()
                .EncryptAsync(definition, Arg.Any<string?>(), "Store", "t1", AbortToken);
        }
        else
        {
            await _encryptionService.Received(1).EncryptAsync(definition, "light", "Store", "t1", AbortToken);
        }
    }

    [Fact]
    public async Task should_clear_encrypted_setting_without_decrypting_existing_ciphertext_when_versioned_value_is_null()
    {
        // given an encrypted setting whose stored ciphertext can no longer be decrypted (e.g. shredded key)
        var definition = new SettingDefinition("App.Theme", isEncrypted: true);
        _definitionManager.FindAsync("App.Theme", AbortToken).Returns(definition);
        _providerManager.Providers.Returns([new FakeStoreSettingValueProvider(_store)]);
        _store
            .GetAllVersionedAsync(Arg.Any<HashSet<string>>(), "Store", "t1", AbortToken)
            .Returns(new VersionedSettingValues([new SettingValue("App.Theme", "corrupt-ciphertext")], "current"));
        _encryptionService
            .DecryptAsync(definition, "corrupt-ciphertext", "Store", "t1", AbortToken)
            .ThrowsAsync(new ConflictException(new DefaultSettingErrorsDescriptor().DecryptionFailed("App.Theme")));
        _store
            .SetAllVersionedAsync(Arg.Any<IReadOnlyDictionary<string, string?>>(), "Store", "t1", "current", AbortToken)
            .Returns("cleared-version");

        // when
        var result = await _sut.SetVersionedAndCommitAsync(
            _Values(null),
            "Store",
            "t1",
            "current",
            cancellationToken: AbortToken
        );

        // then clearing writes null without calling DecryptAsync or EncryptAsync
        result.Should().Be("cleared-version");
        await _encryptionService
            .DidNotReceiveWithAnyArgs()
            .DecryptAsync(default!, default, default!, default, AbortToken);
        await _encryptionService
            .DidNotReceiveWithAnyArgs()
            .EncryptAsync(default!, default, default!, default, AbortToken);
        await _store
            .Received(1)
            .SetAllVersionedAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(values => values["App.Theme"] == null),
                "Store",
                "t1",
                "current",
                AbortToken
            );
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_when_two_providers_share_the_name()
    {
        // given — a version covers one store, so a name shared by two writable providers has no single version
        _providerManager.Providers.Returns([
            new FakeStoreSettingValueProvider(_store),
            new FakeStoreSettingValueProvider(_store),
        ]);

        // when
        var act = () =>
            _sut.SetVersionedAndCommitAsync(_Values("dark"), "Store", "t1", "v1", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<NotSupportedException>();
        await _store
            .DidNotReceive()
            .SetAllVersionedAsync(
                Arg.Any<IReadOnlyDictionary<string, string?>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_refuse_a_versioned_read_through_a_provider_that_cannot_version()
    {
        // given
        _providerManager.Providers.Returns([new FakeSettingValueProvider { Name = "Store" }]);

        // when
        var act = () =>
            _sut.GetVersionedAsync(
                [Setting.FromRuntimeName<string?>("App.Theme")],
                "Store",
                "t1",
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<NotSupportedException>();
    }

    [Fact]
    public async Task should_reject_an_empty_versioned_save()
    {
        // when
        var act = () =>
            _sut.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal),
                "Store",
                "t1",
                "v1",
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static Dictionary<string, string?> _Values(string? theme)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal) { ["App.Theme"] = theme };
    }
}
