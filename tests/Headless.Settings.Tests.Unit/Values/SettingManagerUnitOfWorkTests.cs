// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Settings;
using Headless.Settings.Resources;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Tests.Fakes;

namespace Tests.Values;

public sealed class SettingManagerUnitOfWorkTests : TestBase
{
    private const string _Writer = "Tenant";
    private const string _Fallback = "Global";

    private readonly ISettingDefinitionManager _definitionManager = Substitute.For<ISettingDefinitionManager>();
    private readonly ISettingValueStore _valueStore = Substitute.For<ISettingValueStore>();

    private readonly ISettingValueProviderManager _valueProviderManager =
        Substitute.For<ISettingValueProviderManager>();

    private readonly ICurrentTenant _currentTenant = Substitute.For<ICurrentTenant>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly IEnlistableSettingValueProvider _writer = Substitute.For<IEnlistableSettingValueProvider>();
    private readonly IEnlistableSettingValueProvider _fallback = Substitute.For<IEnlistableSettingValueProvider>();
    private readonly ISettingEncryptionService _encryption = Substitute.For<ISettingEncryptionService>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly List<Func<ValueTask>> _afterCommit = [];
    private readonly SettingManager _sut;

    public SettingManagerUnitOfWorkTests()
    {
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("prod/orders-7d");
        _writer.Name.Returns(_Writer);
        _writer.StoresEncryptedValues.Returns(true);
        _fallback.Name.Returns(_Fallback);
        _fallback.StoresEncryptedValues.Returns(true);
        _valueProviderManager.Providers.Returns([_writer, _fallback]);
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());

        _sut = new SettingManager(
            _definitionManager,
            _valueStore,
            _valueProviderManager,
            _encryption,
            new DefaultSettingErrorsDescriptor(),
            hostIdentity,
            _currentTenant,
            _bus
        );
    }

    [Fact]
    public async Task should_write_through_the_enlisted_provider_path_and_announce_only_after_commit()
    {
        // given
        _Define("App.Theme");
        _currentTenant.Id.Returns("tenant-a");
        _currentTenant.Name.Returns("Tenant A");

        // when the write ran in tenant-a, and the unit completes after the code left it
        await _sut.SetAsync(_unit, _Values("App.Theme", "dark"), _Writer, "tenant-a", cancellationToken: AbortToken);
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(SettingTopics.Changed, default, null, AbortToken);
        _currentTenant.Id.Returns((string?)null);
        await _CommitAsync();

        // then
        await _writer
            .Received(1)
            .SetAllEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyList<KeyValuePair<SettingDefinition, string?>>>(x => x.Single().Value == "dark"),
                "tenant-a",
                AbortToken
            );
        await _writer.DidNotReceiveWithAnyArgs().SetAllAsync(default!, default, AbortToken);
        _currentTenant.Received(1).Change("tenant-a", "Tenant A");
        await _bus.Received(1)
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Is<SettingChangedMessage>(m =>
                    m.SettingNames.Single() == "App.Theme"
                    && m.ProviderName == _Writer
                    && m.ProviderKey == "tenant-a"
                    && m.OriginHostName == "prod/orders-7d"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_save_a_versioned_group_through_the_unit_and_announce_only_after_commit()
    {
        // given an encrypted setting whose plaintext the save does not change
        var secret = new SettingDefinition("App.Secret", isEncrypted: true);
        _definitionManager.FindAsync("App.Secret", AbortToken).Returns(secret);
        _writer
            .GetAllEnlistedAsync(_unit, Arg.Any<SettingDefinition[]>(), "tenant-a", AbortToken)
            .Returns([new SettingValue("App.Secret", "ciphertext")]);
        _encryption.DecryptAsync(secret, "ciphertext", _Writer, "tenant-a", AbortToken).Returns("same");
        _writer
            .SetAllVersionedEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyList<KeyValuePair<SettingDefinition, string?>>>(x => x.Single().Value == "ciphertext"),
                "tenant-a",
                "v1",
                AbortToken
            )
            .Returns("v2");

        // when
        var version = await _sut.SetVersionedAsync(
            _unit,
            _Values("App.Secret", "same"),
            _Writer,
            "tenant-a",
            "v1",
            AbortToken
        );

        // then the stored ciphertext was read inside the unit, not on another connection
        version.Should().Be("v2");
        await _writer.DidNotReceiveWithAnyArgs().GetAllVersionedAsync(default!, default, AbortToken);
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(SettingTopics.Changed, default, null, AbortToken);
        await _CommitAsync();
        await _bus.ReceivedWithAnyArgs(1).PublishAsync(SettingTopics.Changed, default, null, AbortToken);
    }

    [Fact]
    public async Task should_reject_a_stale_versioned_save_in_a_unit_and_register_no_announcement()
    {
        // given
        _Define("App.Theme");
        _writer
            .SetAllVersionedEnlistedAsync(default!, default!, default, default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<string>(new System.Data.DBConcurrencyException("changed")));

        // when
        var act = () =>
            _sut.SetVersionedAsync(
                _unit,
                _Values("App.Theme", "dark"),
                _Writer,
                "tenant-a",
                "stale",
                cancellationToken: AbortToken
            );

        // then
        (await act.Should().ThrowExactlyAsync<VersionMismatchException>())
            .Which.Error.Code.Should()
            .Be(SettingErrors.Codes.SettingVersionMismatch);
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_store_every_value_in_the_unit_without_reading_a_lower_provider()
    {
        // given a lower provider that already supplies one of the written values
        _Define("App.Theme");
        _Define("App.Locale");
        _Define("App.Font");
        _fallback
            .GetAllEnlistedAsync(_unit, Arg.Any<SettingDefinition[]>(), null, AbortToken)
            .Returns([new SettingValue("App.Theme", "dark"), new SettingValue("App.Locale", "en")]);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["App.Theme"] = "dark",
            ["App.Locale"] = "ar",
            ["App.Font"] = null,
        };

        // when
        await _sut.SetAsync(_unit, values, _Writer, "tenant-a", cancellationToken: AbortToken);

        // then the equal value is stored like the other, and null still clears
        await _writer
            .Received(1)
            .SetAllEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyList<KeyValuePair<SettingDefinition, string?>>>(x =>
                    x.Count == 3 && x[0].Value == "dark" && x[1].Value == "ar" && x[2].Value == null
                ),
                "tenant-a",
                AbortToken
            );
        await _fallback.DidNotReceiveWithAnyArgs().GetAllEnlistedAsync(default!, default!, default, AbortToken);
        await _fallback.DidNotReceiveWithAnyArgs().GetOrDefaultEnlistedAsync(default!, default!, default, AbortToken);
        await _fallback.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_answer_an_enlisted_read_from_the_ordinary_one_by_default()
    {
        // given a configuration-style provider, whose values do not live in the unit's database
        var definition = _Define("App.Theme");
        var configuration = new FakeSettingValueProvider { Name = "Configuration" };
        await configuration.SetAsync(definition, "dark", providerKey: null, AbortToken);
        ISettingValueReadProvider sut = configuration;

        // when
        var single = await sut.GetOrDefaultEnlistedAsync(_unit, definition, providerKey: null, AbortToken);
        var batch = await sut.GetAllEnlistedAsync(_unit, [definition], providerKey: null, AbortToken);

        // then
        single.Should().Be("dark");
        batch.Should().ContainSingle().Which.Value.Should().Be("dark");
    }

    [Fact]
    public async Task should_refuse_a_provider_that_cannot_enlist()
    {
        // given a writer that implements only the autonomous members
        _Define("App.Theme");
        _valueProviderManager.Providers.Returns([new FakeSettingValueProvider { Name = _Writer }]);

        // when
        var act = () =>
            _sut.SetAsync(_unit, _Values("App.Theme", "dark"), _Writer, "tenant-a", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage($"*'{_Writer}'*");
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_every_provider_of_a_name_when_one_cannot_enlist()
    {
        // given two writers under one name, of which only the first can join the unit
        _Define("App.Theme");
        _valueProviderManager.Providers.Returns([_writer, new FakeSettingValueProvider { Name = _Writer }]);

        // when
        var set = () =>
            _sut.SetAsync(_unit, _Values("App.Theme", "dark"), _Writer, "tenant-a", cancellationToken: AbortToken);
        var delete = () => _sut.DeleteAsync(_unit, _Writer, "tenant-a", AbortToken);

        // then the unit holds no half of the write or the delete
        await set.Should().ThrowAsync<NotSupportedException>();
        await delete.Should().ThrowAsync<NotSupportedException>();
        await _writer.DidNotReceiveWithAnyArgs().SetAllEnlistedAsync(default!, default!, default, AbortToken);
        await _writer.DidNotReceiveWithAnyArgs().DeleteAllEnlistedAsync(default!, (string?)default, AbortToken);
    }

    [Fact]
    public async Task should_refuse_an_undefined_setting_before_writing_or_registering_work()
    {
        // given
        _definitionManager.FindAsync("Missing", AbortToken).Returns((SettingDefinition?)null);

        // when
        var act = () =>
            _sut.SetAsync(_unit, _Values("Missing", "x"), _Writer, "tenant-a", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
        await _writer.DidNotReceiveWithAnyArgs().SetAllEnlistedAsync(default!, default!, default, AbortToken);
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_through_the_provider_enlisted_path_and_announce_after_commit()
    {
        // given
        _writer.DeleteAllEnlistedAsync(_unit, "tenant-a", AbortToken).Returns(["App.Theme", "App.Locale"]);

        // when
        await _sut.DeleteAsync(_unit, _Writer, "tenant-a", AbortToken);

        // then
        await _writer.DidNotReceiveWithAnyArgs().DeleteAllAsync((string?)default, AbortToken);
        _valueStore.ReceivedCalls().Should().BeEmpty();
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(SettingTopics.Changed, default, null, AbortToken);
        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Is<SettingChangedMessage>(m => m.SettingNames.Count == 2),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_register_no_announcement_when_an_enlisted_delete_removed_nothing()
    {
        // given
        _writer.DeleteAllEnlistedAsync(_unit, "tenant-a", AbortToken).Returns([]);

        // when
        await _sut.DeleteAsync(_unit, _Writer, "tenant-a", AbortToken);

        // then
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_what_an_unregistered_provider_left_in_the_store()
    {
        // given
        _valueStore.DeleteEnlistedAsync(_unit, "Retired", "tenant-a", AbortToken).Returns(["App.Theme"]);

        // when
        await _sut.DeleteAsync(_unit, "Retired", "tenant-a", AbortToken);

        // then
        _afterCommit.Should().ContainSingle();
    }

    [Fact]
    public async Task should_refuse_an_enlisted_delete_when_the_provider_cannot_enlist()
    {
        // given
        _valueProviderManager.Providers.Returns([new FakeSettingValueProvider { Name = "Vault" }]);

        // when
        var act = () => _sut.DeleteAsync(_unit, "Vault", "tenant-a", AbortToken);

        // then
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*'Vault'*");
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_null_unit()
    {
        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                null!,
                _Values("App.Theme", "dark"),
                _Writer,
                "tenant-a",
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_refuse_completed_unit_when_enlisted_set_receives_empty_values()
    {
        // given
        _unit.State.Returns(UnitOfWorkState.Completed);

        // when
        var act = () =>
            _sut.SetAsync(
                _unit,
                new Dictionary<string, string?>(StringComparer.Ordinal),
                _Writer,
                "tenant-a",
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        await _writer.DidNotReceiveWithAnyArgs().SetAllEnlistedAsync(default!, default!, default, AbortToken);
        _valueStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_skip_provider_and_callbacks_when_enlisted_set_receives_empty_values_on_active_unit()
    {
        // given
        _unit.State.Returns(UnitOfWorkState.Active);

        // when
        await _sut.SetAsync(
            _unit,
            new Dictionary<string, string?>(StringComparer.Ordinal),
            _Writer,
            "tenant-a",
            AbortToken
        );

        // then
        await _writer.DidNotReceiveWithAnyArgs().SetAllEnlistedAsync(default!, default!, default, AbortToken);
        _valueStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(UnitOfWorkState.Completed)]
    [InlineData(UnitOfWorkState.Failed)]
    [InlineData(UnitOfWorkState.Completing)]
    public async Task should_refuse_inactive_unit_when_enlisted_delete_targets_a_read_only_provider(
        UnitOfWorkState state
    )
    {
        // given
        _valueProviderManager.Providers.Returns([
            new FakeReadOnlySettingValueProvider { Name = SettingValueProviderNames.Configuration },
        ]);
        _unit.State.Returns(state);

        // when
        var act = () => _sut.DeleteAsync(_unit, SettingValueProviderNames.Configuration, "tenant-a", AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        _valueStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_allow_enlisted_delete_targeting_a_read_only_provider_on_active_unit()
    {
        // given
        _valueProviderManager.Providers.Returns([
            new FakeReadOnlySettingValueProvider { Name = SettingValueProviderNames.Configuration },
        ]);
        _unit.State.Returns(UnitOfWorkState.Active);

        // when
        await _sut.DeleteAsync(_unit, SettingValueProviderNames.Configuration, "tenant-a", AbortToken);

        // then
        _valueStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_publish_resolved_provider_key_after_commit_for_enlisted_ambient_write_and_global_delete()
    {
        // given
        _Define("App.Theme");
        _currentTenant.Id.Returns("tenant-a");
        var store = Substitute.For<ISettingValueStore>();
        store
            .DeleteEnlistedAsync(_unit, SettingValueProviderNames.Global, providerKey: null, AbortToken)
            .Returns(["App.Theme"]);
        var tenantProvider = new TenantSettingValueProvider(store, _currentTenant);
        var globalProvider = new GlobalSettingValueProvider(store);
        _valueProviderManager.Providers.Returns([tenantProvider, globalProvider]);

        var published = new List<SettingChangedMessage>();
        _ = _bus.PublishAsync(
            SettingTopics.Changed,
            Arg.Do<SettingChangedMessage>(published.Add),
            Arg.Any<PublishOptions>(),
            Arg.Any<CancellationToken>()
        );

        // when — ambient tenant is active at write time, then cleared before commit;
        // Global delete passes a non-null key that normalizes to null.
        await _sut.SetAsync(
            _unit,
            _Values("App.Theme", "dark"),
            SettingValueProviderNames.Tenant,
            providerKey: null,
            cancellationToken: AbortToken
        );
        await _sut.DeleteAsync(_unit, SettingValueProviderNames.Global, "x", AbortToken);
        _currentTenant.Id.Returns((string?)null);
        await _CommitAsync();

        // then
        published
            .Select(m => (m.ProviderName, m.ProviderKey))
            .Should()
            .Equal((SettingValueProviderNames.Tenant, "tenant-a"), (SettingValueProviderNames.Global, null));
    }

    private SettingDefinition _Define(string name)
    {
        var definition = new SettingDefinition(name);
        _definitionManager.FindAsync(name, AbortToken).Returns(definition);

        return definition;
    }

    private static Dictionary<string, string?> _Values(string name, string? value)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal) { [name] = value };
    }

    private async Task _CommitAsync()
    {
        foreach (var work in _afterCommit)
        {
            await work();
        }
    }
}
