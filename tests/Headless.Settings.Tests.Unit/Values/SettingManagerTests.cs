// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Settings;
using Headless.Settings.Resources;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;
using Tests.Fakes;

namespace Tests.Values;

public sealed class SettingManagerTests : TestBase
{
    private readonly ISettingDefinitionManager _definitionManager;
    private readonly ISettingValueStore _valueStore;
    private readonly ISettingValueProviderManager _valueProviderManager;
    private readonly ISettingEncryptionService _encryptionService;
    private readonly IBus _bus;
    private readonly IHostIdentityAccessor _hostIdentity;
    private readonly SettingManager _sut;

    public SettingManagerTests()
    {
        _definitionManager = Substitute.For<ISettingDefinitionManager>();
        _valueStore = Substitute.For<ISettingValueStore>();
        _valueProviderManager = Substitute.For<ISettingValueProviderManager>();
        _encryptionService = Substitute.For<ISettingEncryptionService>();
        _bus = Substitute.For<IBus>();
        _hostIdentity = Substitute.For<IHostIdentityAccessor>();
        _hostIdentity.HostName.Returns("prod/orders-7d");

        _sut = _CreateSut(bus: _bus);
    }

    [Fact]
    public async Task should_refuse_a_null_setting_in_a_batch()
    {
        // when
        Func<Task>[] acts =
        [
            async () => await _sut.GetAllAsync([null!], AbortToken),
            async () => await _sut.GetAllAsync([null!], "Global", cancellationToken: AbortToken),
            async () => await _sut.GetVersionedAsync([null!], "Global", cancellationToken: AbortToken),
        ];

        // then
        foreach (var act in acts)
        {
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    #region Provider restrictions

    [Fact]
    public async Task should_skip_a_provider_the_remaining_settings_exclude_in_batch_read()
    {
        // The user provider supports none of the names, and a store refuses an empty batch.
        var theme = new SettingDefinition("App.Theme");
        theme.Providers.Add("Global");
        var userProvider = new FakeSettingValueProvider { Name = "User", RefuseEmptyBatch = true };
        var globalProvider = new FakeSettingValueProvider { Name = "Global", RefuseEmptyBatch = true };
        globalProvider.SetValue("App.Theme", "dark");
        _SetupAll([theme], userProvider, globalProvider);

        var result = await _sut.GetAllAsync([_Key("App.Theme")], AbortToken);

        result["App.Theme"].Value.Should().Be("dark");
        userProvider.GetAllCallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_not_use_a_default_the_setting_excludes_in_a_typed_read()
    {
        // given a default, and a provider list that leaves the default out
        var limit = new SettingDefinition("App.Limit", "7");
        limit.Providers.Add("Global");
        var defaults = new FakeSettingValueProvider { Name = SettingValueProviderNames.DefaultValue };
        defaults.SetValue("App.Limit", "7");
        _SetupSingle(limit, new FakeSettingValueProvider { Name = "Global" }, defaults);

        // when
        var restricted = async () => await _sut.GetAsync(Setting.FromRuntimeName<int>("App.Limit"), AbortToken);

        // then the read says how to allow it, and listing the provider is enough
        await restricted.Should().ThrowAsync<InvalidOperationException>().WithMessage("*list 'DefaultValue'*");
        limit.Providers.Add(SettingValueProviderNames.DefaultValue);
        (await _sut.GetAsync(Setting.FromRuntimeName<int>("App.Limit"), AbortToken)).Should().Be(7);
    }

    [Fact]
    public async Task should_refuse_a_write_through_a_provider_the_setting_excludes()
    {
        var theme = new SettingDefinition("App.Theme");
        theme.Providers.Add("Global");
        _SetupSingle(theme, _Provider("Tenant"));

        var act = () =>
            _sut.SetAndCommitAsync(_Key("App.Theme"), "dark", "Tenant", "tenant-1", cancellationToken: AbortToken);

        var error = (await act.Should().ThrowExactlyAsync<ConflictException>()).Which.Error;
        error.Code.Should().Be(SettingErrors.Codes.SettingProviderNotAllowed);
    }

    [Fact]
    public async Task should_ignore_a_value_from_a_provider_the_setting_excludes_on_single_read()
    {
        var theme = new SettingDefinition("App.Theme");
        theme.Providers.Add("Global");
        _SetupSingle(theme, _Provider("Tenant", ("App.Theme", "stray")), _Provider("Global", ("App.Theme", "dark")));

        var result = await _sut.GetValueAsync(_Key("App.Theme"), cancellationToken: AbortToken);

        result.Value.Should().Be("dark");
    }

    [Fact]
    public async Task should_read_a_non_inherited_setting_when_no_provider_is_named()
    {
        // Narrowing to "the provider named null" used to read nothing at all.
        var password = new SettingDefinition("Smtp.Password", isInherited: false);
        _SetupSingle(password, _Provider("User"), _Provider("Global", ("Smtp.Password", "secret")));

        var result = await _sut.GetValueAsync(_Key("Smtp.Password"), cancellationToken: AbortToken);

        result.Value.Should().Be("secret");
    }

    [Fact]
    public async Task should_stop_at_the_named_provider_when_a_setting_is_not_inherited()
    {
        var password = new SettingDefinition("Smtp.Password", isInherited: false);
        _SetupSingle(
            password,
            _Provider("User", ("Smtp.Password", "user")),
            _Provider("Tenant"),
            _Provider("Global", ("Smtp.Password", "secret"))
        );

        var result = await _sut.GetValueAsync(
            _Key("Smtp.Password"),
            providerName: "Tenant",
            cancellationToken: AbortToken
        );

        result.Value.Should().BeNull();
        result.Provider.Should().BeNull();
    }

    [Theory]
    [InlineData(null, SettingScope.Global, "global")]
    [InlineData("User", SettingScope.Global, "global")]
    [InlineData("Tenant", SettingScope.Global, "global")]
    [InlineData(null, SettingScope.Tenant, "tenant")]
    [InlineData("User", SettingScope.Tenant, "tenant")]
    [InlineData("Global", SettingScope.Tenant, "global")]
    [InlineData(null, SettingScope.User, "user")]
    [InlineData("User", SettingScope.User, "user")]
    public async Task should_read_only_levels_the_scope_includes_from_the_first_or_a_named_provider(
        string? providerName,
        SettingScope scope,
        string expected
    )
    {
        // given a value at every level
        _SetupSingle(
            new SettingDefinition("App.Theme", scope: scope),
            _Level(SettingScope.User),
            _Level(SettingScope.Tenant),
            _Level(SettingScope.Global)
        );

        // when the same manager reads twice, so the second read uses what the first one kept
        var first = await _sut.GetValueAsync(_Key("App.Theme"), providerName, cancellationToken: AbortToken);
        var second = await _sut.GetValueAsync(_Key("App.Theme"), providerName, cancellationToken: AbortToken);

        // then
        first.Value.Should().Be(expected);
        second.Value.Should().Be(expected);

        static FakeSettingValueProvider _Level(SettingScope level)
        {
            var provider = new FakeSettingValueProvider { Name = level.ToString(), Scope = level };
            provider.SetValue("App.Theme", level.ToString().ToLowerInvariant());

            return provider;
        }
    }

    [Fact]
    public async Task should_read_nothing_when_the_named_provider_is_not_registered()
    {
        _SetupSingle(new SettingDefinition("App.Theme"), _Provider("Global", ("App.Theme", "dark")));

        var result = await _sut.GetValueAsync(
            _Key("App.Theme"),
            providerName: "Missing",
            cancellationToken: AbortToken
        );

        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_follow_the_current_definition_when_its_provider_rules_change_between_reads()
    {
        // given: a definition a dynamic reload can replace, or code can change in place
        var userProvider = _Provider("User", ("App.Theme", "light"));
        var globalProvider = _Provider("Global", ("App.Theme", "dark"));
        var theme = new SettingDefinition("App.Theme");
        _SetupSingle(theme, userProvider, globalProvider);
        var before = await _sut.GetValueAsync(_Key("App.Theme"), cancellationToken: AbortToken);

        // when: the same definition stops accepting the user provider
        theme.Providers.Add("Global");
        var changed = await _sut.GetValueAsync(_Key("App.Theme"), cancellationToken: AbortToken);

        // when: a reload publishes a new definition under the name that accepts every provider again
        _definitionManager.FindAsync("App.Theme", AbortToken).Returns(new SettingDefinition("App.Theme"));
        var reloaded = await _sut.GetValueAsync(_Key("App.Theme"), cancellationToken: AbortToken);

        // when: the reloaded definition is no longer inherited, so a named read stops at its provider
        _definitionManager
            .FindAsync("App.Theme", AbortToken)
            .Returns(new SettingDefinition("App.Theme", isInherited: false));
        _valueProviderManager.Providers.Returns([_Provider("User"), globalProvider]);
        var narrowed = await _sut.GetValueAsync(_Key("App.Theme"), providerName: "User", cancellationToken: AbortToken);

        // then
        before.Value.Should().Be("light");
        changed.Value.Should().Be("dark");
        reloaded.Value.Should().Be("light");
        narrowed.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_not_encrypt_values_written_to_a_writable_provider_with_stores_encrypted_values_false()
    {
        // given a writable provider that manages its own secret storage (StoresEncryptedValues = false)
        var definition = new SettingDefinition("Vault.Secret", isEncrypted: true);
        var vault = new PlaintextWritableSettingValueProvider("Vault");
        _SetupSingle(definition, vault);

        // when
        await _sut.SetAndCommitAsync(
            _Key("Vault.Secret"),
            "plain-secret",
            "Vault",
            "k1",
            cancellationToken: AbortToken
        );
        var read = await _sut.GetValueAsync(_Key("Vault.Secret"), "Vault", "k1", cancellationToken: AbortToken);

        // then the manager stores plaintext without calling encryptionService and reads plaintext back
        vault.StoredValue.Should().Be("plain-secret");
        read.Value.Should().Be("plain-secret");
        await _encryptionService
            .DidNotReceiveWithAnyArgs()
            .EncryptAsync(default!, default, default!, default, AbortToken);
        await _encryptionService
            .DidNotReceiveWithAnyArgs()
            .DecryptAsync(default!, default, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_query_subsequent_providers_with_the_same_name_for_non_inherited_settings_in_get_all()
    {
        // given two providers sharing the same providerName; only the second holds the non-inherited setting
        var setting = new SettingDefinition("Local.Key", isInherited: false);
        var first = _Provider("Custom");
        var second = _ProviderWithKey("Custom", "Local.Key", "from-second", "k1");
        var lower = _Provider("Global", ("Local.Key", "from-global"));
        _SetupAll([setting], first, second, lower);

        // when
        var all = await _sut.GetAllAsync("Custom", "k1", fallback: true, cancellationToken: AbortToken);
        var subset = await _sut.GetAllAsync(
            [_Key("Local.Key")],
            "Custom",
            "k1",
            fallback: true,
            cancellationToken: AbortToken
        );

        // then both batch reads find the value in the second provider of the same name
        all.Should().ContainSingle().Which.Value.Should().Be("from-second");
        subset.Should().ContainSingle().Which.Value.Should().Be("from-second");
    }

    #endregion

    #region GetAsync

    [Fact]
    public async Task should_find_value_from_providers()
    {
        _SetupSingle(new SettingDefinition("TestSetting"), _Provider("Provider1", ("TestSetting", "test-value")));

        var result = await _sut.GetValueAsync(_Key("TestSetting"), cancellationToken: AbortToken);

        result.Value.Should().Be("test-value");
    }

    [Fact]
    public async Task should_throw_when_setting_not_defined()
    {
        _definitionManager.FindAsync("UndefinedSetting", AbortToken).Returns((SettingDefinition?)null);

        Func<Task> action = async () =>
            _ = await _sut.GetValueAsync(_Key("UndefinedSetting"), cancellationToken: AbortToken);

        await action.Should().ThrowExactlyAsync<ConflictException>();
    }

    [Fact]
    public async Task should_skip_to_specified_provider()
    {
        _SetupSingle(
            new SettingDefinition("TestSetting"),
            _Provider("Provider1", ("TestSetting", "value1")),
            _Provider("Provider2", ("TestSetting", "value2")),
            _Provider("Provider3", ("TestSetting", "value3"))
        );

        var result = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("TestSetting"),
            providerName: "Provider2",
            cancellationToken: AbortToken
        );

        result.Value.Should().Be("value2");
    }

    [Fact]
    public async Task should_use_provider_key_when_specified()
    {
        const string providerKey = "tenant-123";
        _SetupSingle(
            new SettingDefinition("TestSetting"),
            _ProviderWithKey("Provider1", "TestSetting", "keyed-value", providerKey)
        );

        var result = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("TestSetting"),
            providerName: "Provider1",
            providerKey: providerKey,
            cancellationToken: AbortToken
        );

        result.Value.Should().Be("keyed-value");
    }

    [Fact]
    public async Task should_fallback_through_providers()
    {
        _SetupSingle(
            new SettingDefinition("TestSetting", isInherited: true),
            _Provider("Provider1"),
            _Provider("Provider2"),
            _Provider("Provider3", ("TestSetting", "fallback-value"))
        );

        var result = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("TestSetting"),
            fallback: true,
            cancellationToken: AbortToken
        );

        result.Value.Should().Be("fallback-value");
    }

    [Fact]
    public async Task should_not_fallback_when_disabled()
    {
        _SetupSingle(
            new SettingDefinition("TestSetting", isInherited: true),
            _Provider("Provider1"),
            _Provider("Provider2", ("TestSetting", "provider2-value"))
        );

        var result = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("TestSetting"),
            providerName: "Provider1",
            fallback: false,
            cancellationToken: AbortToken
        );

        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_decrypt_encrypted_settings()
    {
        var definition = new SettingDefinition("EncryptedSetting", isEncrypted: true);
        _SetupSingle(definition, _CreateStoreProvider("EncryptedSetting", "encrypted-data", batch: false));
        _SetupDecryptAnyScope(definition, "encrypted-data", "decrypted-data");

        var result = await _sut.GetValueAsync(_Key("EncryptedSetting"), cancellationToken: AbortToken);

        result.Value.Should().Be("decrypted-data");
        _AssertDecryptedOnce(definition, "encrypted-data");
    }

    [Theory]
    [InlineData("get")]
    [InlineData("get-all")]
    public async Task should_throw_argument_null_when_required_name_is_null(string operation)
    {
        Func<Task> action = operation switch
        {
            "get" => async () => _ = await _sut.GetValueAsync(_Key(null!), cancellationToken: AbortToken),
            "get-all" => async () => _ = await _sut.GetAllAsync(null!, cancellationToken: AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        await action.Should().ThrowExactlyAsync<ArgumentNullException>();
    }

    #endregion

    #region GetAllAsync (setting names)

    [Fact]
    public async Task should_get_all_for_setting_names()
    {
        var settings = new HashSet<string>(StringComparer.Ordinal) { "Setting1", "Setting2" };
        _SetupAll(
            [new("Setting1", defaultValue: "default1"), new("Setting2", defaultValue: "default2")],
            _Provider("Provider1", ("Setting1", "value1"), ("Setting2", "value2"))
        );

        var result = await _sut.GetAllAsync([.. settings.Select(name => _Key(name))], AbortToken);

        result.Should().HaveCount(2);
        result["Setting1"].Value.Should().Be("value1");
        result["Setting2"].Value.Should().Be("value2");
        // The resolving provider is attributed; the batch read carries no explicit key so Key stays null.
        result["Setting1"].Provider!.Name.Should().Be("Provider1");
        result["Setting1"].Provider!.Key.Should().BeNull();
        result["Setting2"].Provider!.Name.Should().Be("Provider1");
    }

    [Fact]
    public async Task should_read_a_name_list_with_duplicates_like_the_equivalent_set()
    {
        var provider = _Provider("Provider1", ("Setting1", "value1"), ("Setting2", "value2"));
        _SetupAll([new("Setting1", defaultValue: "default1"), new("Setting2", defaultValue: "default2")], provider);

        var fromSet = await _sut.GetAllAsync(
            [.. new HashSet<string>(StringComparer.Ordinal) { "Setting1", "Setting2" }.Select(name => _Key(name))],
            AbortToken
        );
        var setReads = provider.GetAllCallCount;

        var fromList = await _sut.GetAllAsync(
            [.. new List<string> { "Setting1", "Setting2", "Setting1" }.Select(name => _Key(name))],
            AbortToken
        );

        // One provider read per call, and the duplicate folds into one entry.
        fromList.Should().BeEquivalentTo(fromSet);
        provider.GetAllCallCount.Should().Be(setReads * 2);
    }

    [Fact]
    public async Task should_read_a_name_array_with_duplicates_within_a_provider_like_the_equivalent_set()
    {
        const string providerName = "Provider1";
        _SetupAll(
            [new("Setting1", isInherited: true), new("Setting2", isInherited: true)],
            _Provider(providerName, ("Setting1", "value1"), ("Setting2", "value2"))
        );

        var fromSet = await _sut.GetAllAsync([_Key("Setting1")], providerName, cancellationToken: AbortToken);
        var fromArray = await _sut.GetAllAsync(
            new[] { _Key("Setting1"), _Key("Setting1") },
            providerName,
            cancellationToken: AbortToken
        );

        fromArray.Should().ContainSingle();
        fromArray.Should().BeEquivalentTo(fromSet);
    }

    [Fact]
    public async Task should_prefer_stored_value_over_default_in_batch()
    {
        var settings = new HashSet<string>(StringComparer.Ordinal) { "RequireTwoFactor" };
        _SetupAll(
            [new("RequireTwoFactor", defaultValue: "false")],
            _Provider("Global", ("RequireTwoFactor", "true")),
            _Provider("Default", ("RequireTwoFactor", "false"))
        );

        var result = await _sut.GetAllAsync([.. settings.Select(name => _Key(name))], AbortToken);

        result["RequireTwoFactor"].Value.Should().Be("true");
        result["RequireTwoFactor"].Provider!.Name.Should().Be("Global");
    }

    [Fact]
    public async Task should_apply_provider_precedence_per_setting_in_batch()
    {
        var settings = new HashSet<string>(StringComparer.Ordinal) { "Setting1", "Setting2", "Setting3" };
        _SetupAll(
            [new("Setting1"), new("Setting2"), new("Setting3")],
            _Provider("User", ("Setting1", "user1")),
            _Provider("Tenant", ("Setting1", "tenant1"), ("Setting2", "tenant2")),
            _Provider("Default", ("Setting1", "default1"), ("Setting2", "default2"), ("Setting3", "default3"))
        );

        var result = await _sut.GetAllAsync([.. settings.Select(name => _Key(name))], AbortToken);

        result["Setting1"].Value.Should().Be("user1");
        result["Setting1"].Provider!.Name.Should().Be("User");
        result["Setting2"].Value.Should().Be("tenant2");
        result["Setting2"].Provider!.Name.Should().Be("Tenant");
        result["Setting3"].Value.Should().Be("default3");
        result["Setting3"].Provider!.Name.Should().Be("Default");
    }

    [Fact]
    public async Task should_stop_consulting_providers_once_every_name_is_resolved()
    {
        Setting[] settings = [_Key("Setting1")];
        var defaultProvider = Substitute.For<ISettingValueReadProvider>();
        defaultProvider.Name.Returns("Default");
        defaultProvider.GetAllAsync(default!, default, AbortToken).ReturnsForAnyArgs([]);
        _SetupAll([new("Setting1")], _Provider("User", ("Setting1", "user1")), defaultProvider);

        var result = await _sut.GetAllAsync(settings, AbortToken);

        // The lower-priority provider is never queried.
        result["Setting1"].Value.Should().Be("user1");
        await defaultProvider.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_not_decrypt_non_store_values_in_batch()
    {
        // An encrypted setting whose only value is the plaintext definition default.
        var settings = new HashSet<string>(StringComparer.Ordinal) { "Smtp.Password" };
        var definition = new SettingDefinition("Smtp.Password", defaultValue: "changeme", isEncrypted: true);
        _SetupAll([definition], _ReadOnlyProvider("Default", "Smtp.Password", "changeme"));

        var result = await _sut.GetAllAsync([.. settings.Select(name => _Key(name))], AbortToken);

        result["Smtp.Password"].Value.Should().Be("changeme");
        _AssertNotDecrypted();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_decrypt_writable_provider_values_in_batch(bool useStoreProvider)
    {
        // Both StoreSettingValueProvider and custom ISettingValueProvider hold ciphertext and must be decrypted.
        var settings = new HashSet<string>(StringComparer.Ordinal) { "Smtp.Password" };
        var definition = new SettingDefinition("Smtp.Password", isEncrypted: true);
        ISettingValueReadProvider provider = useStoreProvider
            ? _CreateStoreProvider("Smtp.Password", "encrypted-data")
            : _Provider("Custom", ("Smtp.Password", "encrypted-data"));

        _SetupAll([definition], provider);
        _SetupDecryptAnyScope(definition, "encrypted-data", "plain-data");

        var result = await _sut.GetAllAsync([.. settings.Select(name => _Key(name))], AbortToken);

        result["Smtp.Password"].Value.Should().Be("plain-data");
        _AssertDecryptedOnce(definition, "encrypted-data");
    }

    #endregion

    #region GetAllAsync (provider name)

    [Fact]
    public async Task should_get_all_for_provider()
    {
        const string providerName = "Provider1";
        _SetupAll(
            [new("Setting1", isInherited: true), new("Setting2", isInherited: true)],
            _Provider(providerName, ("Setting1", "value1"), ("Setting2", "value2"))
        );

        var result = await _sut.GetAllAsync(providerName, cancellationToken: AbortToken);

        result.Should().HaveCount(2);
        result
            .Should()
            .Contain(static sv =>
                string.Equals(sv.Name, "Setting1", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value1", StringComparison.Ordinal)
            );
        result
            .Should()
            .Contain(static sv =>
                string.Equals(sv.Name, "Setting2", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value2", StringComparison.Ordinal)
            );
        result
            .Should()
            .OnlyContain(sv =>
                sv.Provider != null && string.Equals(sv.Provider.Name, providerName, StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_get_all_for_setting_names_within_a_provider()
    {
        const string providerName = "Provider1";
        Setting[] requested = [_Key("Setting1"), _Key("Setting3")];
        _SetupAll(
            [
                new("Setting1", isInherited: true),
                new("Setting2", isInherited: true),
                new("Setting3", isInherited: true),
            ],
            _Provider(providerName, ("Setting1", "value1"), ("Setting2", "value2"), ("Setting3", "value3"))
        );

        var result = await _sut.GetAllAsync(requested, providerName, cancellationToken: AbortToken);

        // The unrequested setting is absent: the caller pays for what it asked for.
        result.Should().HaveCount(2);
        result
            .Should()
            .Contain(static sv =>
                string.Equals(sv.Name, "Setting1", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value1", StringComparison.Ordinal)
            );
        result
            .Should()
            .Contain(static sv =>
                string.Equals(sv.Name, "Setting3", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value3", StringComparison.Ordinal)
            );
        result.Should().NotContain(static sv => string.Equals(sv.Name, "Setting2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_not_fall_past_the_named_provider_for_setting_names_without_fallback()
    {
        Setting[] requested = [_Key("Setting1")];
        _SetupAll(
            [new("Setting1", isInherited: true)],
            _Provider("Provider1"),
            _Provider("Provider2", ("Setting1", "from-provider-2"))
        );

        var result = await _sut.GetAllAsync(requested, "Provider1", fallback: false, cancellationToken: AbortToken);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_first_provider_value_for_inherited_setting_with_fallback()
    {
        const string providerName = "Account";
        const string providerKey = "account-123";
        _SetupAll(
            [new("Preferences.Locale", isInherited: true)],
            _ProviderWithKey(providerName, "Preferences.Locale", "en-US", providerKey),
            _Provider("Default", ("Preferences.Locale", "ar-EG"))
        );

        var result = await _sut.GetAllAsync(providerName, providerKey, fallback: true, cancellationToken: AbortToken);

        var resolved = result.Should().ContainSingle().Which;
        resolved.Value.Should().Be("en-US");
        resolved.Provider!.Name.Should().Be(providerName);
        resolved.Provider!.Key.Should().Be(providerKey);
    }

    [Fact]
    public async Task should_not_fall_back_for_non_inherited_setting()
    {
        var defaultProvider = _Provider("Default", ("Preferences.Locale", "ar-EG"));
        _SetupAll([new("Preferences.Locale", isInherited: false)], _Provider("Account"), defaultProvider);

        var result = await _sut.GetAllAsync("Account", fallback: true, cancellationToken: AbortToken);

        result.Should().BeEmpty();
        defaultProvider.GetAllCallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_read_each_provider_once_regardless_of_definition_count()
    {
        const string providerName = "Account";
        var accountProvider = _Provider(providerName, ("Setting1", "value1"));
        var defaultProvider = _Provider("Default", ("Setting2", "value2"));
        _SetupAll(
            [
                new("Setting1", isInherited: true),
                new("Setting2", isInherited: true),
                new("Setting3", isInherited: false),
            ],
            accountProvider,
            defaultProvider
        );

        var result = await _sut.GetAllAsync(providerName, fallback: true, cancellationToken: AbortToken);

        result.Should().HaveCount(2);
        result
            .Should()
            .Contain(sv =>
                string.Equals(sv.Name, "Setting1", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value1", StringComparison.Ordinal)
                && string.Equals(sv.Provider!.Name, providerName, StringComparison.Ordinal)
            );
        result
            .Should()
            .Contain(static sv =>
                string.Equals(sv.Name, "Setting2", StringComparison.Ordinal)
                && string.Equals(sv.Value, "value2", StringComparison.Ordinal)
                && string.Equals(sv.Provider!.Name, "Default", StringComparison.Ordinal)
            );

        // Head serves the non-inherited group and the inherited group; fallback serves only what remained unresolved.
        accountProvider.GetAllCallCount.Should().Be(2);
        defaultProvider.GetAllCallCount.Should().Be(1);
    }

    [Fact]
    public async Task should_not_decrypt_value_resolved_from_fallback_provider()
    {
        var definition = new SettingDefinition("Smtp.Password", defaultValue: "changeme", isEncrypted: true);
        _SetupAll(
            [definition],
            _CreateStoreProvider("Smtp.Password", value: null),
            _ReadOnlyProvider("Default", "Smtp.Password", "changeme")
        );

        var result = await _sut.GetAllAsync("Store", fallback: true, cancellationToken: AbortToken);

        var resolved = result.Should().ContainSingle().Which;
        resolved.Value.Should().Be("changeme");
        resolved.Provider!.Name.Should().Be("Default");
        _AssertNotDecrypted();
    }

    [Fact]
    public async Task should_decrypt_value_resolved_from_store_provider()
    {
        var definition = new SettingDefinition("Smtp.Password", isEncrypted: true);
        _SetupAll([definition], _CreateStoreProvider("Smtp.Password", "encrypted-data"));
        _SetupDecryptAnyScope(definition, "encrypted-data", "plain-data");

        var result = await _sut.GetAllAsync("Store", cancellationToken: AbortToken);

        result.Should().ContainSingle().Which.Value.Should().Be("plain-data");
        _AssertDecryptedOnce(definition, "encrypted-data");
    }

    [Fact]
    public async Task should_decrypt_a_non_inherited_value_with_the_requested_provider_key()
    {
        var definition = new SettingDefinition("Smtp.Password", isInherited: false, isEncrypted: true);
        _SetupAll([definition], _CreateStoreProvider("Smtp.Password", "encrypted-data", providerKey: "tenant-1"));
        _encryptionService
            .DecryptAsync(definition, "encrypted-data", "Store", "tenant-1", Arg.Any<CancellationToken>())
            .Returns("plain-data");

        var result = await _sut.GetAllAsync("Store", "tenant-1", cancellationToken: AbortToken);

        // The key that decides the encryption scope is the one the value was read under.
        var resolved = result.Should().ContainSingle().Which;
        resolved.Value.Should().Be("plain-data");
        resolved.Provider.Should().Be(new SettingValueProvider("Store", "tenant-1"));
    }

    #endregion

    #region Change signal

    [Fact]
    public async Task should_publish_the_changed_name_and_scope_after_a_write()
    {
        _SetupSingle(new SettingDefinition("TestSetting"), _Provider("Provider1"));

        await _sut.SetAndCommitAsync(_Key("TestSetting"), "value", "Provider1", "key1", cancellationToken: AbortToken);

        await _AssertPublishedAsync(static m =>
            m.SettingNames.Count == 1
            && string.Equals(m.SettingNames[0], "TestSetting", StringComparison.Ordinal)
            && string.Equals(m.ProviderName, "Provider1", StringComparison.Ordinal)
            && string.Equals(m.ProviderKey, "key1", StringComparison.Ordinal)
            && string.Equals(m.OriginHostName, "prod/orders-7d", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task should_not_publish_a_value_with_the_change_signal()
    {
        var definition = new SettingDefinition("SecretSetting", isEncrypted: true);
        _SetupSingle(definition, _Provider("Provider1"));
        _encryptionService
            .EncryptAsync(definition, "plaintext", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns("ciphertext");

        await _sut.SetAndCommitAsync(
            _Key("SecretSetting"),
            "plaintext",
            "Provider1",
            providerKey: null,
            cancellationToken: AbortToken
        );

        // The signal names the setting and nothing else, so neither plaintext nor ciphertext reaches the bus.
        await _AssertPublishedAsync(static m =>
            m.SettingNames.Count == 1 && string.Equals(m.SettingNames[0], "SecretSetting", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task should_publish_every_removed_name_when_a_provider_scope_is_deleted()
    {
        _valueStore.DeleteAsync("Provider1", "key1", AbortToken).Returns(["Setting1", "Setting2"]);

        await _sut.DeleteAndCommitAsync("Provider1", "key1", AbortToken);

        await _AssertPublishedAsync(static m =>
            m.SettingNames.Count == 2
            && m.SettingNames.Contains("Setting1")
            && m.SettingNames.Contains("Setting2")
            && string.Equals(m.ProviderName, "Provider1", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task should_not_publish_when_a_delete_removed_nothing()
    {
        _valueStore.DeleteAsync("Provider1", "key1", AbortToken).Returns([]);

        await _sut.DeleteAndCommitAsync("Provider1", "key1", AbortToken);

        await _AssertNotPublishedAsync();
    }

    [Fact]
    public async Task should_write_successfully_when_no_bus_is_registered()
    {
        var definition = new SettingDefinition("TestSetting");
        var provider = _Provider("Provider1");
        _SetupSingle(definition, provider);
        var busless = _CreateSut(bus: null);

        var act = () =>
            busless.SetAndCommitAsync(
                Setting.FromRuntimeName<string>("TestSetting"),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: AbortToken
            );

        await act.Should().NotThrowAsync();
        (await provider.GetOrDefaultAsync(definition, providerKey: null, AbortToken)).Should().Be("value");
    }

    [Fact]
    public async Task should_keep_the_write_when_the_announcement_fails()
    {
        var definition = new SettingDefinition("TestSetting");
        var provider = _Provider("Provider1");
        _SetupSingle(definition, provider);
        _bus.PublishAsync(SettingTopics.Changed, default, default, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<PublishReceipt>(new InvalidOperationException("broker down")));

        var act = () =>
            _sut.SetAndCommitAsync(
                _Key("TestSetting"),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: AbortToken
            );

        await act.Should().NotThrowAsync();
        (await provider.GetOrDefaultAsync(definition, providerKey: null, AbortToken)).Should().Be("value");
    }

    [Fact]
    public async Task should_complete_a_committed_save_when_the_caller_cancels_during_the_announcement()
    {
        var definition = new SettingDefinition("TestSetting");
        _definitionManager.FindAsync("TestSetting", Arg.Any<CancellationToken>()).Returns(definition);
        _valueProviderManager.Providers.Returns([_Provider("Provider1")]);

        using var cts = new CancellationTokenSource();
        _bus.PublishAsync(SettingTopics.Changed, default, default, AbortToken)
            .ReturnsForAnyArgs<Task<PublishReceipt>>(async _ =>
            {
                await cts.CancelAsync();
                throw new OperationCanceledException(cts.Token);
            });

        var act = () =>
            _sut.SetAndCommitAsync(
                _Key("TestSetting"),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: cts.Token
            );

        // The write is durable, so the announcement runs on its own token and its failure is only logged.
        await act.Should().NotThrowAsync();
        await _bus.Received(1)
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Any<SettingChangedMessage>(),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
    }

    #endregion

    #region SetAsync

    [Fact]
    public async Task should_set_value_for_provider()
    {
        var definition = new SettingDefinition("TestSetting");
        var provider = _Provider("Provider1");
        _SetupSingle(definition, provider);

        await _sut.SetAndCommitAsync(
            _Key("TestSetting"),
            "new-value",
            "Provider1",
            null,
            cancellationToken: AbortToken
        );

        (await provider.GetOrDefaultAsync(definition, cancellationToken: AbortToken)).Should().Be("new-value");
    }

    [Fact]
    public async Task should_encrypt_before_storing()
    {
        var definition = new SettingDefinition("EncryptedSetting", isEncrypted: true);
        var provider = _Provider("Provider1");
        _SetupSingle(definition, provider);
        _encryptionService
            .EncryptAsync(
                definition,
                "plain-value",
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns("encrypted-value");

        await _sut.SetAndCommitAsync(
            _Key("EncryptedSetting"),
            "plain-value",
            "Provider1",
            null,
            cancellationToken: AbortToken
        );

        _ = _encryptionService
            .Received(1)
            .EncryptAsync(definition, "plain-value", "Provider1", null, Arg.Any<CancellationToken>());
        (await provider.GetOrDefaultAsync(definition, cancellationToken: AbortToken)).Should().Be("encrypted-value");
    }

    [Theory]
    [InlineData(SettingValueProviderNames.Tenant, "tenant-1")]
    [InlineData(SettingValueProviderNames.User, "user-1")]
    [InlineData(SettingValueProviderNames.Global, null)]
    public async Task should_keep_a_value_equal_to_the_default_after_the_default_changes(string scope, string? key)
    {
        // given a scope whose language equals the default
        var definition = new SettingDefinition("Language", defaultValue: "en");
        _SetupSingle(definition, _Provider(scope), new DefaultValueSettingValueProvider());
        await _sut.SetAndCommitAsync(_Key("Language"), "en", scope, key, cancellationToken: AbortToken);

        // when the default changes
        definition.DefaultValue = "ar";

        // then the scope still reads what it set
        var value = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("Language"),
            scope,
            key,
            cancellationToken: AbortToken
        );
        value.Value.Should().Be("en");
        value.Provider.Should().Be(new SettingValueProvider(scope, key));
    }

    [Theory]
    [InlineData(SettingValueProviderNames.Tenant, "tenant-1")]
    [InlineData(SettingValueProviderNames.User, "user-1")]
    public async Task should_inherit_again_after_a_null_write(string scope, string key)
    {
        // given a scope that stored the default's value
        var definition = new SettingDefinition("Language", defaultValue: "en");
        var provider = _Provider(scope);
        provider.SetValue("Language", "en", key);
        _SetupSingle(definition, provider, new DefaultValueSettingValueProvider());

        // when
        await _sut.SetAndCommitAsync(_Key("Language"), null, scope, key, cancellationToken: AbortToken);
        definition.DefaultValue = "ar";

        // then the stored value is gone, and the scope follows the default
        (await provider.GetOrDefaultAsync(definition, key, AbortToken)).Should().BeNull();
        var value = await _sut.GetValueAsync(
            Setting.FromRuntimeName<string?>("Language"),
            scope,
            key,
            cancellationToken: AbortToken
        );
        value.Value.Should().Be("ar");
    }

    [Fact]
    public async Task should_store_an_encrypted_value_that_equals_the_inherited_plaintext()
    {
        var definition = new SettingDefinition("SecretSetting", isInherited: true, isEncrypted: true);
        var provider1 = _Provider("Provider1", ("SecretSetting", "old-cipher"));
        var provider2 = _Provider("Provider2", ("SecretSetting", "fallback-cipher"));
        _SetupSingle(definition, provider1, provider2);
        _encryptionService
            .DecryptAsync(definition, "fallback-cipher", "Provider2", null, Arg.Any<CancellationToken>())
            .Returns("fallback-value");
        _encryptionService
            .EncryptAsync(definition, "fallback-value", "Provider1", null, Arg.Any<CancellationToken>())
            .Returns("new-cipher");

        await _sut.SetAndCommitAsync(
            _Key("SecretSetting"),
            "fallback-value",
            "Provider1",
            null,
            cancellationToken: AbortToken
        );

        (await provider1.GetOrDefaultAsync(definition, cancellationToken: AbortToken)).Should().Be("new-cipher");
        _ = _encryptionService
            .DidNotReceiveWithAnyArgs()
            .DecryptAsync(default!, default, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_throw_when_provider_readonly()
    {
        var readOnlyProvider = Substitute.For<ISettingValueReadProvider>();
        readOnlyProvider.Name.Returns("ReadOnlyProvider");
        _SetupSingle(new SettingDefinition("TestSetting"), readOnlyProvider);

        var action = () =>
            _sut.SetAndCommitAsync(
                _Key("TestSetting"),
                "value",
                "ReadOnlyProvider",
                null,
                cancellationToken: AbortToken
            );

        await action.Should().ThrowExactlyAsync<ConflictException>();
    }

    [Fact]
    public async Task should_write_a_batch_in_one_provider_call_and_announce_every_name_once()
    {
        var setting1 = new SettingDefinition("Setting1");
        var setting2 = new SettingDefinition("Setting2");
        var provider = Substitute.For<ISettingValueProvider>();
        provider.Name.Returns("Provider1");
        _definitionManager.FindAsync("Setting1", AbortToken).Returns(setting1);
        _definitionManager.FindAsync("Setting2", AbortToken).Returns(setting2);
        _valueProviderManager.Providers.Returns([provider]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Setting1"] = "a",
            ["Setting2"] = null,
        };

        await _sut.SetAndCommitAsync(values, "Provider1", "key1", cancellationToken: AbortToken);

        await provider
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<SettingDefinition, string?>>>(writes =>
                    writes.Count == 2
                    && writes[0].Key == setting1
                    && string.Equals(writes[0].Value, "a", StringComparison.Ordinal)
                    && writes[1].Key == setting2
                    && writes[1].Value == null
                ),
                "key1",
                AbortToken
            );
        await _AssertPublishedAsync(static m =>
            m.SettingNames.Count == 2
            && m.SettingNames.Contains("Setting1")
            && m.SettingNames.Contains("Setting2")
            && string.Equals(m.ProviderName, "Provider1", StringComparison.Ordinal)
            && string.Equals(m.ProviderKey, "key1", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task should_store_and_clear_every_value_in_a_batch()
    {
        var setting1 = new SettingDefinition("Setting1");
        var setting2 = new SettingDefinition("Setting2");
        var provider = _Provider("Provider1", ("Setting2", "old"));
        _definitionManager.FindAsync("Setting1", AbortToken).Returns(setting1);
        _definitionManager.FindAsync("Setting2", AbortToken).Returns(setting2);
        _valueProviderManager.Providers.Returns([provider]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Setting1"] = "a",
            ["Setting2"] = null,
        };

        await _sut.SetAndCommitAsync(values, "Provider1", null, cancellationToken: AbortToken);

        (await provider.GetOrDefaultAsync(setting1, cancellationToken: AbortToken)).Should().Be("a");
        (await provider.GetOrDefaultAsync(setting2, cancellationToken: AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_write_nothing_when_a_name_in_the_batch_is_not_defined()
    {
        var setting1 = new SettingDefinition("Setting1");
        var provider = _Provider("Provider1");
        _SetupSingle(setting1, provider);
        _definitionManager.FindAsync("Missing", AbortToken).Returns((SettingDefinition?)null);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Setting1"] = "a", ["Missing"] = "b" };

        var action = () => _sut.SetAndCommitAsync(values, "Provider1", null, cancellationToken: AbortToken);

        await action.Should().ThrowExactlyAsync<ConflictException>();
        (await provider.GetOrDefaultAsync(setting1, cancellationToken: AbortToken)).Should().BeNull();
        await _AssertNotPublishedAsync();
    }

    [Fact]
    public async Task should_write_nothing_when_a_same_named_provider_is_read_only()
    {
        // First "Provider1" is writable and a second one registered under the same name is not.
        var setting1 = new SettingDefinition("Setting1");
        var writable = _Provider("Provider1");
        var readOnly = Substitute.For<ISettingValueReadProvider>();
        readOnly.Name.Returns("Provider1");
        _SetupSingle(setting1, writable, readOnly);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Setting1"] = "a" };

        var action = () => _sut.SetAndCommitAsync(values, "Provider1", null, cancellationToken: AbortToken);

        await action.Should().ThrowExactlyAsync<ConflictException>();
        (await writable.GetOrDefaultAsync(setting1, cancellationToken: AbortToken)).Should().BeNull();
        await _AssertNotPublishedAsync();
    }

    [Fact]
    public async Task should_write_and_announce_nothing_for_an_empty_batch()
    {
        var provider = Substitute.For<ISettingValueProvider>();
        provider.Name.Returns("Provider1");
        _valueProviderManager.Providers.Returns([provider]);

        await _sut.SetAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal),
            "Provider1",
            null,
            cancellationToken: AbortToken
        );

        await provider.DidNotReceiveWithAnyArgs().SetAllAsync(default!, default, AbortToken);
        await _AssertNotPublishedAsync();
    }

    [Fact]
    public async Task should_store_a_batch_as_given_without_reading_a_lower_provider()
    {
        _definitionManager.FindAsync("Setting1", AbortToken).Returns(new SettingDefinition("Setting1"));
        _definitionManager.FindAsync("Setting2", AbortToken).Returns(new SettingDefinition("Setting2"));
        _definitionManager.FindAsync("Setting3", AbortToken).Returns(new SettingDefinition("Setting3"));

        var writer = Substitute.For<ISettingValueProvider>();
        writer.Name.Returns("Tenant");
        var fallback = Substitute.For<ISettingValueReadProvider>();
        fallback.Name.Returns("Global");
        _valueProviderManager.Providers.Returns([writer, fallback]);
        fallback
            .GetAllAsync(Arg.Any<SettingDefinition[]>(), null, AbortToken)
            .Returns([new SettingValue("Setting1", "same"), new SettingValue("Setting2", "different")]);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Setting1"] = "same",
            ["Setting2"] = "override",
            ["Setting3"] = null,
        };

        await _sut.SetAndCommitAsync(values, "Tenant", "t1", cancellationToken: AbortToken);

        // The value equal to the global one is stored like the other, and null still clears.
        await writer
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<SettingDefinition, string?>>>(w =>
                    w.Count == 3 && w[0].Value == "same" && w[1].Value == "override" && w[2].Value == null
                ),
                "t1",
                AbortToken
            );
        await fallback.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default, AbortToken);
        await fallback.DidNotReceiveWithAnyArgs().GetOrDefaultAsync(default!, default, AbortToken);
    }

    #endregion

    #region DeleteAsync

    [Fact]
    public async Task should_delete_all_provider_values_in_one_store_call()
    {
        const string providerName = "Provider1";
        const string providerKey = "tenant-123";
        _valueStore.DeleteAsync(providerName, providerKey, AbortToken).Returns(["Setting1", "Setting2"]);

        await _sut.DeleteAndCommitAsync(providerName, providerKey, AbortToken);

        await _valueStore.Received(1).DeleteAsync(providerName, providerKey, AbortToken);
        await _valueStore.DidNotReceiveWithAnyArgs().GetAllProviderValuesAsync(default!, default, AbortToken);
        await _valueStore.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_delete_the_values_a_custom_provider_keeps_outside_the_store()
    {
        // given a writable provider with its own storage
        var custom = new FakeSettingValueProvider { Name = "Vault" };
        custom.SetValue("Setting1", "a", "tenant-1");
        custom.SetValue("Setting2", "b", "tenant-1");
        custom.SetValue("Setting1", "c", "tenant-2");
        _valueProviderManager.Providers.Returns([custom]);

        // when
        await _sut.DeleteAndCommitAsync("Vault", "tenant-1", AbortToken);

        // then only that scope is gone, and the change names what the provider removed
        var setting = new SettingDefinition("Setting1");
        (await custom.GetOrDefaultAsync(setting, "tenant-1", AbortToken)).Should().BeNull();
        (await custom.GetOrDefaultAsync(setting, "tenant-2", AbortToken)).Should().Be("c");
        await _AssertPublishedAsync(static m =>
            m.SettingNames.Count == 2 && string.Equals(m.ProviderName, "Vault", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tenant-1 ")]
    public async Task should_refuse_an_invalid_delete_key_before_it_reaches_a_provider(string? providerKey)
    {
        // given the Tenant provider, which reads a null key as the ambient tenant
        _valueProviderManager.Providers.Returns([
            new TenantSettingValueProvider(_valueStore, new TestCurrentTenant { Id = "ambient" }),
        ]);

        // when
        var autonomous = () => _sut.DeleteAndCommitAsync(SettingValueProviderNames.Tenant, providerKey!, AbortToken);
        var enlisted = () =>
            _sut.DeleteAsync(Substitute.For<IUnitOfWork>(), SettingValueProviderNames.Tenant, providerKey!, AbortToken);

        // then
        await autonomous.Should().ThrowAsync<ArgumentException>();
        await enlisted.Should().ThrowAsync<ArgumentException>();
        _valueStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_global_values_whatever_key_the_caller_names()
    {
        // given the Global provider, which stores every value without a key
        _valueProviderManager.Providers.Returns([new GlobalSettingValueProvider(_valueStore)]);
        _valueStore.DeleteAsync(SettingValueProviderNames.Global, (string?)null, AbortToken).Returns(["Setting1"]);

        // when
        await _sut.DeleteAndCommitAsync(SettingValueProviderNames.Global, "ignored", AbortToken);

        // then
        await _valueStore.Received(1).DeleteAsync(SettingValueProviderNames.Global, (string?)null, AbortToken);
        await _AssertPublishedAsync(static m => m.SettingNames.Count == 1);
    }

    [Fact]
    public async Task should_announce_every_committed_delete_when_the_cache_fault_is_thrown()
    {
        // given two providers under one name: the first deletes, and the store behind the second deletes its row but
        // cannot reach the cache afterwards
        var custom = new FakeSettingValueProvider { Name = SettingValueProviderNames.Tenant };
        custom.SetValue("Setting1", "a", "tenant-1");
        var repository = Substitute.For<ISettingValueRecordRepository>();
        repository
            .GetListAsync(SettingValueProviderNames.Tenant, "tenant-1", AbortToken)
            .Returns([
                new SettingValueRecord(Guid.NewGuid(), "Setting2", "b", SettingValueProviderNames.Tenant, "tenant-1"),
            ]);
        var cache = Substitute.For<ICache<SettingValueCacheItem>>();
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        var store = new SettingValueStore(
            repository,
            _definitionManager,
            Substitute.For<IGuidGenerator>(),
            cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );
        _valueProviderManager.Providers.Returns([
            custom,
            new TenantSettingValueProvider(store, new TestCurrentTenant()),
        ]);

        // when
        var act = () => _sut.DeleteAndCommitAsync(SettingValueProviderNames.Tenant, "tenant-1", AbortToken);

        // then the caller sees the fault, and peers still learn that both values are gone
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("cache down");
        await _AssertPublishedAsync(static m =>
            m.SettingNames.Order(StringComparer.Ordinal).SequenceEqual(["Setting1", "Setting2"])
        );
    }

    [Fact]
    public async Task should_delete_nothing_for_a_read_only_provider()
    {
        // given
        var readOnly = Substitute.For<ISettingValueReadProvider>();
        readOnly.Name.Returns("Configuration");
        _valueProviderManager.Providers.Returns([readOnly]);

        // when
        await _sut.DeleteAndCommitAsync("Configuration", "key", AbortToken);

        // then
        _valueStore.ReceivedCalls().Should().BeEmpty();
        await _AssertNotPublishedAsync();
    }

    #endregion

    #region Store provider chain

    [Fact]
    public async Task should_read_every_store_provider_in_one_cache_call_when_all_are_cached()
    {
        var (sut, cache) = _CreateStoreChain(out var userKey, out var tenantKey, out var globalKey);
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken)
            .Returns(
                new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal)
                {
                    [userKey] = new(new SettingValueCacheItem(null), hasValue: true),
                    [tenantKey] = new(new SettingValueCacheItem(null), hasValue: true),
                    [globalKey] = new(new SettingValueCacheItem("global-value"), hasValue: true),
                }
            );

        var result = await sut.GetValueAsync(_Key("TestSetting"), cancellationToken: AbortToken);

        result.Value.Should().Be("global-value");
        result.Provider.Should().Be(new SettingValueProvider(GlobalSettingValueProvider.ProviderName, null));
        await cache
            .Received(1)
            .GetAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { userKey, tenantKey, globalKey })),
                AbortToken
            );
        await cache.DidNotReceiveWithAnyArgs().GetAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_ask_the_provider_when_its_cached_entry_is_missing()
    {
        var (sut, cache) = _CreateStoreChain(out var userKey, out var tenantKey, out var globalKey);
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken)
            .Returns(
                new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal)
                {
                    [userKey] = CacheValue<SettingValueCacheItem>.NoValue,
                    [tenantKey] = new(new SettingValueCacheItem(null), hasValue: true),
                    [globalKey] = new(new SettingValueCacheItem("global-value"), hasValue: true),
                }
            );
        cache
            .GetAsync(userKey, AbortToken)
            .Returns(new CacheValue<SettingValueCacheItem>(new SettingValueCacheItem("user-value"), hasValue: true));

        var result = await sut.GetValueAsync(_Key("TestSetting"), cancellationToken: AbortToken);

        result.Value.Should().Be("user-value");
        result.Provider.Should().Be(new SettingValueProvider(UserSettingValueProvider.ProviderName, null));
        await cache.Received(1).GetAsync(userKey, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_no_provider_after_the_one_that_answers_when_the_cache_has_an_in_process_tier(
        bool batch
    )
    {
        // given the user overrides the setting, so no read ever fills the tenant's or the global entry
        var (sut, cache) = _CreateStoreChain(out var userKey, out _, out _, hasMemoryTier: true);
        cache
            .GetAsync(userKey, AbortToken)
            .Returns(new CacheValue<SettingValueCacheItem>(new SettingValueCacheItem("user-value"), hasValue: true));
        var definition = new SettingDefinition("TestSetting");
        _definitionManager.GetAllAsync(AbortToken).Returns([definition]);

        // when
        var result = batch
            ? (await sut.GetAllAsync([_Key("TestSetting")], AbortToken))["TestSetting"]
            : await sut.GetValueAsync(_Key("TestSetting"), cancellationToken: AbortToken);

        // then
        result.Value.Should().Be("user-value");
        result.Provider!.Name.Should().Be(UserSettingValueProvider.ProviderName);
        cache
            .ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name.StartsWith("Get", StringComparison.Ordinal))
            .Should()
            .Be(1);
    }

    #endregion

    [Fact]
    public async Task should_publish_resolved_provider_key_for_ambient_writes_and_global_deletes()
    {
        // given — Tenant, User, and Global store providers with ambient tenant and user
        const string settingName = "App.Theme";
        _definitionManager.FindAsync(settingName, AbortToken).Returns(new SettingDefinition(settingName));

        var store = Substitute.For<ISettingValueStore>();
        store
            .SetAllVersionedAsync(
                Arg.Any<IReadOnlyDictionary<string, string?>>(),
                SettingValueProviderNames.Tenant,
                "tenant-a",
                "v1",
                AbortToken
            )
            .Returns("v2");
        store.DeleteAsync(SettingValueProviderNames.Global, providerKey: null, AbortToken).Returns([settingName]);

        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns("tenant-a");
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(new UserId("user-1"));

        var tenantProvider = new TenantSettingValueProvider(store, currentTenant);
        var userProvider = new UserSettingValueProvider(store, currentUser);
        var globalProvider = new GlobalSettingValueProvider(store);

        _valueProviderManager.Providers.Returns([userProvider, tenantProvider, globalProvider]);

        var published = new List<SettingChangedMessage>();
        _ = _bus.PublishAsync(
            SettingTopics.Changed,
            Arg.Do<SettingChangedMessage>(published.Add),
            Arg.Any<PublishOptions>(),
            Arg.Any<CancellationToken>()
        );

        // when
        await _sut.SetAndCommitAsync(_Key(settingName), "dark", SettingValueProviderNames.Tenant, null, AbortToken);
        await _sut.UnsetAndCommitAsync(_Key(settingName), SettingValueProviderNames.Tenant, null, AbortToken);
        await _sut.SetVersionedAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [settingName] = "light" },
            SettingValueProviderNames.Tenant,
            providerKey: null,
            expectedVersion: "v1",
            cancellationToken: AbortToken
        );
        await _sut.SetAndCommitAsync(_Key(settingName), "sepia", SettingValueProviderNames.User, null, AbortToken);
        await _sut.SetAndCommitAsync(_Key(settingName), "default", SettingValueProviderNames.Global, "x", AbortToken);
        await _sut.DeleteAndCommitAsync(SettingValueProviderNames.Global, "x", AbortToken);

        // then — each announcement carries the normalized key written to or deleted from the store
        published
            .Select(m => (m.ProviderName, m.ProviderKey))
            .Should()
            .Equal(
                (SettingValueProviderNames.Tenant, "tenant-a"),
                (SettingValueProviderNames.Tenant, "tenant-a"),
                (SettingValueProviderNames.Tenant, "tenant-a"),
                (SettingValueProviderNames.User, "user-1"),
                (SettingValueProviderNames.Global, null),
                (SettingValueProviderNames.Global, null)
            );
    }

    #region Helpers

    private static Setting<string?> _Key(string name) => Setting.FromRuntimeName<string?>(name);

    private SettingManager _CreateSut(IBus? bus, ISettingValueStore? valueStore = null, ICurrentTenant? tenant = null)
    {
        return new SettingManager(
            _definitionManager,
            valueStore ?? _valueStore,
            _valueProviderManager,
            _encryptionService,
            new DefaultSettingErrorsDescriptor(),
            _hostIdentity,
            tenant ?? Substitute.For<ICurrentTenant>(),
            bus
        );
    }

    private void _SetupSingle(SettingDefinition definition, params ISettingValueReadProvider[] providers)
    {
        _definitionManager.FindAsync(definition.Name, AbortToken).Returns(definition);
        _valueProviderManager.Providers.Returns(providers);
    }

    private void _SetupAll(SettingDefinition[] definitions, params ISettingValueReadProvider[] providers)
    {
        _definitionManager.GetAllAsync(AbortToken).Returns(definitions);
        _valueProviderManager.Providers.Returns(providers);
    }

    private static FakeSettingValueProvider _Provider(string name, params (string SettingName, string Value)[] values)
    {
        var provider = new FakeSettingValueProvider { Name = name };

        foreach (var (settingName, value) in values)
        {
            provider.SetValue(settingName, value);
        }

        return provider;
    }

    private static FakeSettingValueProvider _ProviderWithKey(
        string name,
        string settingName,
        string value,
        string providerKey
    )
    {
        var provider = new FakeSettingValueProvider { Name = name };
        provider.SetValue(settingName, value, providerKey);

        return provider;
    }

    private static FakeReadOnlySettingValueProvider _ReadOnlyProvider(string name, string settingName, string value)
    {
        var provider = new FakeReadOnlySettingValueProvider { Name = name };
        provider.SetValue(settingName, value);

        return provider;
    }

    private FakeStoreSettingValueProvider _CreateStoreProvider(
        string settingName,
        string? value,
        string? providerKey = null,
        bool batch = true
    )
    {
        var store = Substitute.For<ISettingValueStore>();

        if (batch)
        {
            store
                .GetAllAsync(Arg.Any<HashSet<string>>(), "Store", providerKey, AbortToken)
                .Returns([new SettingValue(settingName, value)]);
        }
        else
        {
            store.GetOrDefaultAsync(settingName, "Store", providerKey, AbortToken).Returns(value);
        }

        return new FakeStoreSettingValueProvider(store);
    }

    private void _SetupDecryptAnyScope(SettingDefinition definition, string cipher, string plain)
    {
        _encryptionService
            .DecryptAsync(definition, cipher, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(plain);
    }

    private void _AssertDecryptedOnce(SettingDefinition definition, string cipher)
    {
        _ = _encryptionService
            .Received(1)
            .DecryptAsync(definition, cipher, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    private void _AssertNotDecrypted()
    {
        _ = _encryptionService
            .DidNotReceiveWithAnyArgs()
            .DecryptAsync(default!, default, default!, default, AbortToken);
    }

    private Task _AssertPublishedAsync(Func<SettingChangedMessage, bool> predicate)
    {
        return _bus.Received(1)
            .PublishAsync(
                SettingTopics.Changed,
                Arg.Is<SettingChangedMessage>(m => predicate(m)),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    private Task _AssertNotPublishedAsync()
    {
        return _bus.DidNotReceiveWithAnyArgs().PublishAsync(SettingTopics.Changed, default, default, AbortToken);
    }

    private (SettingManager Sut, ICache<SettingValueCacheItem> Cache) _CreateStoreChain(
        out string userKey,
        out string tenantKey,
        out string globalKey,
        bool hasMemoryTier = false
    )
    {
        const string settingName = "TestSetting";
        var cache = Substitute.For<ICache<SettingValueCacheItem>>();
        var events = hasMemoryTier ? Substitute.For<ICacheEvents>() : CacheEvents.NoOp;
        cache.Events.Returns(events);
        var store = new SettingValueStore(
            Substitute.For<ISettingValueRecordRepository>(),
            _definitionManager,
            Substitute.For<IGuidGenerator>(),
            cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(new UserId("user-1"));
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns("tenant-1");

        _SetupSingle(
            new SettingDefinition(settingName),
            new UserSettingValueProvider(store, user),
            new TenantSettingValueProvider(store, tenant),
            new GlobalSettingValueProvider(store)
        );

        userKey = SettingValueCacheItem.CalculateCacheKey(settingName, UserSettingValueProvider.ProviderName, "user-1");
        tenantKey = SettingValueCacheItem.CalculateCacheKey(
            settingName,
            TenantSettingValueProvider.ProviderName,
            "tenant-1"
        );
        globalKey = SettingValueCacheItem.CalculateCacheKey(settingName, GlobalSettingValueProvider.ProviderName, null);

        return (_CreateSut(bus: _bus, valueStore: store, tenant: tenant), cache);
    }

    [Fact]
    public async Task should_read_store_providers_in_one_cache_call_during_batch_get_all_and_preserve_precedence_and_decryption()
    {
        // given three store-backed providers sharing one SettingValueStore and two settings (one encrypted)
        var theme = new SettingDefinition("App.Theme");
        var secret = new SettingDefinition("App.Secret", isEncrypted: true);
        var cache = Substitute.For<ICache<SettingValueCacheItem>>();
        cache.Events.Returns(CacheEvents.NoOp);
        var store = new SettingValueStore(
            Substitute.For<ISettingValueRecordRepository>(),
            _definitionManager,
            Substitute.For<IGuidGenerator>(),
            cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(new UserId("user-1"));
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns("tenant-1");

        _SetupAll(
            [theme, secret],
            new UserSettingValueProvider(store, user),
            new TenantSettingValueProvider(store, tenant),
            new GlobalSettingValueProvider(store)
        );
        _SetupDecryptAnyScope(secret, "cipher-tenant", "plain-tenant");

        var userTheme = SettingValueCacheItem.CalculateCacheKey(
            theme.Name,
            UserSettingValueProvider.ProviderName,
            "user-1"
        );
        var tenantTheme = SettingValueCacheItem.CalculateCacheKey(
            theme.Name,
            TenantSettingValueProvider.ProviderName,
            "tenant-1"
        );
        var globalTheme = SettingValueCacheItem.CalculateCacheKey(
            theme.Name,
            GlobalSettingValueProvider.ProviderName,
            null
        );
        var userSecret = SettingValueCacheItem.CalculateCacheKey(
            secret.Name,
            UserSettingValueProvider.ProviderName,
            "user-1"
        );
        var tenantSecret = SettingValueCacheItem.CalculateCacheKey(
            secret.Name,
            TenantSettingValueProvider.ProviderName,
            "tenant-1"
        );
        var globalSecret = SettingValueCacheItem.CalculateCacheKey(
            secret.Name,
            GlobalSettingValueProvider.ProviderName,
            null
        );

        IDictionary<string, CacheValue<SettingValueCacheItem>> hits = new Dictionary<
            string,
            CacheValue<SettingValueCacheItem>
        >(StringComparer.Ordinal)
        {
            [userTheme] = new(new SettingValueCacheItem(null), hasValue: true),
            [tenantTheme] = new(new SettingValueCacheItem(null), hasValue: true),
            [globalTheme] = new(new SettingValueCacheItem("dark"), hasValue: true),
            [userSecret] = new(new SettingValueCacheItem(null), hasValue: true),
            [tenantSecret] = new(new SettingValueCacheItem("cipher-tenant"), hasValue: true),
            [globalSecret] = new(new SettingValueCacheItem("cipher-global"), hasValue: true),
        };

        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(hits));

        var sut = _CreateSut(bus: _bus, valueStore: store, tenant: tenant);

        // when
        var result = await sut.GetAllAsync([_Key(theme.Name), _Key(secret.Name)], AbortToken);

        // then one coalesced cache read served all three providers with exact fallback precedence and decryption
        _ = cache.Received(1).GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
        result[theme.Name].Value.Should().Be("dark");
        result[theme.Name]
            .Provider.Should()
            .Be(new SettingValueProvider(GlobalSettingValueProvider.ProviderName, null));
        result[secret.Name].Value.Should().Be("plain-tenant");
        result[secret.Name]
            .Provider.Should()
            .Be(new SettingValueProvider(TenantSettingValueProvider.ProviderName, null));
        _AssertDecryptedOnce(secret, "cipher-tenant");
    }

    private sealed class PlaintextWritableSettingValueProvider(string name) : ISettingValueProvider
    {
        public string Name => name;

        public SettingScope Scope => SettingScope.User;

        public bool StoresEncryptedValues => false;

        public string? StoredValue { get; private set; }

        public Task<string?> GetOrDefaultAsync(
            SettingDefinition setting,
            string? providerKey = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(StoredValue);

        public Task<List<SettingValue>> GetAllAsync(
            SettingDefinition[] settings,
            string? providerKey = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(settings.Select(s => new SettingValue(s.Name, StoredValue)).ToList());

        public Task SetAsync(
            SettingDefinition setting,
            string value,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            StoredValue = value;
            return Task.CompletedTask;
        }

        public Task ClearAsync(
            SettingDefinition setting,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            StoredValue = null;
            return Task.CompletedTask;
        }

        public Task SetAllAsync(
            IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            StoredValue = values[^1].Value;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken)
        {
            StoredValue = null;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>> DeleteAllAsync(
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        )
        {
            StoredValue = null;
            return Task.FromResult<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>>([]);
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
            string providerKeyPrefix,
            CancellationToken cancellationToken
        )
        {
            StoredValue = null;
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            );
        }
    }

    #endregion
}
