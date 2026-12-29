// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Features.Resources;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

public sealed class FeatureManagerTests : TestBase
{
    private readonly IFeatureDefinitionManager _definitionManager;
    private readonly IFeatureValueProviderManager _valueProviderManager;
    private readonly IFeatureValueProvider _provider;
    private readonly IBus _bus;
    private readonly IHostIdentityAccessor _hostIdentity;
    private readonly FeatureManager _sut;

    public FeatureManagerTests()
    {
        _definitionManager = Substitute.For<IFeatureDefinitionManager>();
        _valueProviderManager = Substitute.For<IFeatureValueProviderManager>();
        _provider = Substitute.For<IFeatureValueProvider>();
        _provider.Name.Returns("Provider1");
        _valueProviderManager.ValueProviders.Returns([_provider]);
        _bus = Substitute.For<IBus>();
        _hostIdentity = Substitute.For<IHostIdentityAccessor>();
        _hostIdentity.HostName.Returns("prod/orders-7d");

        _sut = new FeatureManager(
            _definitionManager,
            Substitute.For<IFeatureValueStore>(),
            _valueProviderManager,
            new DefaultFeatureErrorsDescriptor(),
            _hostIdentity,
            Substitute.For<ICurrentTenant>(),
            _bus
        );
    }

    [Fact]
    public async Task should_refuse_a_null_feature_in_a_batch()
    {
        // when
        Func<Task>[] acts =
        [
            async () => await _sut.GetAllAsync([null!], AbortToken),
            async () => await _sut.GetAllAsync([null!], "Provider1", cancellationToken: AbortToken),
            async () => await _sut.GetVersionedAsync([null!], "Provider1", cancellationToken: AbortToken),
        ];

        // then
        foreach (var act in acts)
        {
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_a_scope_local_version_and_return_the_saved_token_or_reject_a_stale_save(bool stale)
    {
        var definition = new FeatureDefinition("Reports");
        _definitionManager.FindAsync("Reports", AbortToken).Returns(definition);
        _provider
            .GetAllVersionedAsync(Arg.Any<IReadOnlyList<FeatureDefinition>>(), "t1", AbortToken)
            .Returns(new VersionedFeatureValues([new FeatureValue("Reports", "true")], "current"));
        var saveCall = _provider.SetAllVersionedAsync(
            Arg.Any<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(),
            "t1",
            "current",
            AbortToken
        );
        if (stale)
        {
            saveCall.ThrowsAsync(new System.Data.DBConcurrencyException("changed"));
        }
        else
        {
            saveCall.Returns("committed");
        }

        var read = await _sut.GetVersionedAsync(
            [Feature.FromRuntimeName<string?>("Reports")],
            "Provider1",
            "t1",
            fallback: false,
            cancellationToken: AbortToken
        );
        read.Version.Should().Be("current");
        read.Values.Should().ContainSingle().Which.Value.Should().Be("true");
        var save = () =>
            _sut.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Reports"] = "false" },
                "Provider1",
                "t1",
                read.Version,
                cancellationToken: AbortToken
            );
        if (stale)
        {
            var exception = (await save.Should().ThrowExactlyAsync<VersionMismatchException>()).Which;
            exception.Error.Code.Should().Be("g:feature_version_mismatch");
            await _bus.DidNotReceive()
                .PublishAsync(
                    FeatureTopics.Changed,
                    Arg.Any<FeatureChangedMessage>(),
                    Arg.Any<PublishOptions>(),
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            (await save()).Should().Be("committed");
            await _bus.Received(1)
                .PublishAsync(
                    FeatureTopics.Changed,
                    Arg.Any<FeatureChangedMessage>(),
                    Arg.Any<PublishOptions>(),
                    CancellationToken.None
                );
        }
    }

    [Fact]
    public async Task should_resolve_requested_features_through_the_provider_chain_when_batch_read()
    {
        // given
        var high = Substitute.For<IFeatureValueProvider>();
        high.Name.Returns("High");
        var low = Substitute.For<IFeatureValueProvider>();
        low.Name.Returns("Low");
        _valueProviderManager.ValueProviders.Returns([high, low]);
        var fromHigh = new FeatureDefinition("FromHigh");
        var fromLow = new FeatureDefinition("FromLow");
        var unset = new FeatureDefinition("Unset");
        var notRequested = new FeatureDefinition("NotRequested");
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([fromHigh, fromLow, unset, notRequested]);
        // NSubstitute auto-returns "" for an unconfigured Task<string?>; a provider without a value returns null.
        high.GetOrDefaultAsync(Arg.Any<FeatureDefinition>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        low.GetOrDefaultAsync(Arg.Any<FeatureDefinition>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        high.GetOrDefaultAsync(fromHigh, null, AbortToken).Returns("h");
        low.GetOrDefaultAsync(fromHigh, null, AbortToken).Returns("shadowed");
        low.GetOrDefaultAsync(fromLow, null, AbortToken).Returns("l");
        high.GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(static callInfo =>
                [
                    .. callInfo
                        .ArgAt<FeatureDefinition[]>(0)
                        .Select(static d => new FeatureValue(
                            d.Name,
                            string.Equals(d.Name, "FromHigh", StringComparison.Ordinal) ? "h" : null
                        )),
                ]
            );
        low.GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(static callInfo =>
                [
                    .. callInfo
                        .ArgAt<FeatureDefinition[]>(0)
                        .Select(static d => new FeatureValue(
                            d.Name,
                            string.Equals(d.Name, "FromLow", StringComparison.Ordinal) ? "l" : null
                        )),
                ]
            );

        // when
        var values = await _sut.GetAllAsync(
            [
                .. new HashSet<string>(StringComparer.Ordinal) { "FromHigh", "FromLow", "Unset", "Undefined" }.Select(
                    Feature.FromRuntimeName<string?>
                ),
            ],
            AbortToken
        );

        // then
        values.Keys.Should().BeEquivalentTo("FromHigh", "FromLow", "Unset");
        values["FromHigh"].Should().Be(new FeatureValue("FromHigh", "h", new FeatureValueProvider("High", null)));
        values["FromLow"].Should().Be(new FeatureValue("FromLow", "l", new FeatureValueProvider("Low", null)));
        values["Unset"].Should().Be(new FeatureValue("Unset", null, null));
        await _definitionManager.DidNotReceive().FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        // one batch read per provider instead of one read per feature per provider
        await high.Received(1).GetAllAsync(Arg.Any<FeatureDefinition[]>(), null, AbortToken);
        await low.Received(1).GetAllAsync(Arg.Any<FeatureDefinition[]>(), null, AbortToken);
        await high.DidNotReceive()
            .GetOrDefaultAsync(Arg.Any<FeatureDefinition>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_ask_lower_providers_only_about_still_unresolved_features()
    {
        // given — High answers every requested name, so Low is never asked
        var high = Substitute.For<IFeatureValueProvider>();
        high.Name.Returns("High");
        var low = Substitute.For<IFeatureValueProvider>();
        low.Name.Returns("Low");
        _valueProviderManager.ValueProviders.Returns([high, low]);
        var feature1 = new FeatureDefinition("Feature1");
        var feature2 = new FeatureDefinition("Feature2");
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([feature1, feature2]);
        high.GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns([new FeatureValue("Feature1", "a"), new FeatureValue("Feature2", "b")]);

        // when
        var values = await _sut.GetAllAsync(
            [
                .. new HashSet<string>(StringComparer.Ordinal) { "Feature1", "Feature2" }.Select(
                    Feature.FromRuntimeName<string?>
                ),
            ],
            AbortToken
        );

        // then
        values["Feature1"].Value.Should().Be("a");
        values["Feature2"].Value.Should().Be("b");
        await low.DidNotReceive()
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_read_a_name_array_with_duplicates_like_the_equivalent_set()
    {
        // given
        var provider = Substitute.For<IFeatureValueProvider>();
        provider.Name.Returns("Store");
        _valueProviderManager.ValueProviders.Returns([provider]);
        _definitionManager
            .GetFeaturesAsync(AbortToken)
            .Returns([new FeatureDefinition("Feature1"), new FeatureDefinition("Feature2")]);
        provider
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(static callInfo =>
                [.. callInfo.ArgAt<FeatureDefinition[]>(0).Select(static d => new FeatureValue(d.Name, "on"))]
            );

        var fromSet = await _sut.GetAllAsync(
            [
                .. new HashSet<string>(StringComparer.Ordinal) { "Feature1", "Feature2" }.Select(
                    Feature.FromRuntimeName<string?>
                ),
            ],
            AbortToken
        );
        provider.ClearReceivedCalls();

        // when
        var fromArray = await _sut.GetAllAsync(
            [.. new[] { "Feature1", "Feature2", "Feature1" }.Select(Feature.FromRuntimeName<string?>)],
            AbortToken
        );

        // then - the duplicate folds into one entry and the provider is asked about each feature once
        fromArray.Should().BeEquivalentTo(fromSet);
        await provider
            .Received(1)
            .GetAllAsync(Arg.Is<FeatureDefinition[]>(static definitions => definitions.Length == 2), null, AbortToken);
    }

    [Fact]
    public async Task should_return_empty_without_reading_definitions_when_batch_read_is_empty()
    {
        // when
        var values = await _sut.GetAllAsync(
            [.. new HashSet<string>(StringComparer.Ordinal).Select(Feature.FromRuntimeName<string?>)],
            AbortToken
        );

        // then
        values.Should().BeEmpty();
        await _definitionManager.DidNotReceive().GetFeaturesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_resolve_named_features_for_provider_with_fallback()
    {
        // given — chain is Top -> Scoped -> Fallback; requesting Scoped skips Top and falls back to Fallback
        var top = Substitute.For<IFeatureValueProvider>();
        top.Name.Returns("Top");
        var scoped = Substitute.For<IFeatureValueProvider>();
        scoped.Name.Returns("Scoped");
        var lower = Substitute.For<IFeatureValueProvider>();
        lower.Name.Returns("Fallback");
        _valueProviderManager.ValueProviders.Returns([top, scoped, lower]);

        var fromScoped = new FeatureDefinition("FromScoped");
        var fromLower = new FeatureDefinition("FromLower");
        var notRequested = new FeatureDefinition("NotRequested");
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([fromScoped, fromLower, notRequested]);

        scoped
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), "scope-1", AbortToken)
            .Returns(static callInfo =>
                [
                    .. callInfo
                        .ArgAt<FeatureDefinition[]>(0)
                        .Select(static d => new FeatureValue(
                            d.Name,
                            string.Equals(d.Name, "FromScoped", StringComparison.Ordinal) ? "s" : null
                        )),
                ]
            );
        lower
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), null, AbortToken)
            .Returns(static callInfo =>
                [
                    .. callInfo
                        .ArgAt<FeatureDefinition[]>(0)
                        .Select(static d => new FeatureValue(
                            d.Name,
                            string.Equals(d.Name, "FromLower", StringComparison.Ordinal) ? "f" : null
                        )),
                ]
            );

        // when
        var values = await _sut.GetAllAsync(
            [
                Feature.FromRuntimeName<string?>("FromScoped"),
                Feature.FromRuntimeName<string?>("FromLower"),
                Feature.FromRuntimeName<string?>("FromScoped"),
                Feature.FromRuntimeName<string?>("Undefined"),
            ],
            "Scoped",
            "scope-1",
            fallback: true,
            AbortToken
        );

        // then
        values
            .Should()
            .Equal(
                new FeatureValue("FromScoped", "s", new FeatureValueProvider("Scoped", "scope-1")),
                new FeatureValue("FromLower", "f", new FeatureValueProvider("Fallback", null))
            );
        await top.DidNotReceive()
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await scoped
            .Received(1)
            .GetAllAsync(Arg.Is<FeatureDefinition[]>(static d => d.Length == 2), "scope-1", AbortToken);
        await lower
            .Received(1)
            .GetAllAsync(
                Arg.Is<FeatureDefinition[]>(static d => d.Length == 1 && d[0].Name == "FromLower"),
                null,
                AbortToken
            );
    }

    [Fact]
    public async Task should_resolve_named_features_for_provider_without_fallback()
    {
        // given
        var scoped = Substitute.For<IFeatureValueProvider>();
        scoped.Name.Returns("Scoped");
        var lower = Substitute.For<IFeatureValueProvider>();
        lower.Name.Returns("Fallback");
        _valueProviderManager.ValueProviders.Returns([scoped, lower]);

        var fromScoped = new FeatureDefinition("FromScoped");
        var fromLower = new FeatureDefinition("FromLower");
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([fromScoped, fromLower]);

        scoped
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), "scope-1", AbortToken)
            .Returns([new FeatureValue("FromScoped", "s"), new FeatureValue("FromLower", null)]);

        // when
        var values = await _sut.GetAllAsync(
            [Feature.FromRuntimeName<string?>("FromScoped"), Feature.FromRuntimeName<string?>("FromLower")],
            "Scoped",
            "scope-1",
            fallback: false,
            AbortToken
        );

        // then
        values.Should().Equal(new FeatureValue("FromScoped", "s", new FeatureValueProvider("Scoped", "scope-1")));
        await lower
            .DidNotReceive()
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_return_empty_when_scoped_batch_read_is_empty_or_unmatched()
    {
        // when — empty names skips definition read
        var empty = await _sut.GetAllAsync([], "Provider1", "key", fallback: true, AbortToken);

        // then
        empty.Should().BeEmpty();
        await _definitionManager.DidNotReceive().GetFeaturesAsync(Arg.Any<CancellationToken>());

        // given — undefined names returns empty without querying providers
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([new FeatureDefinition("Defined")]);

        // when
        var undefined = await _sut.GetAllAsync(
            [Feature.FromRuntimeName<string?>("Missing")],
            "Provider1",
            "key",
            fallback: true,
            AbortToken
        );

        // then
        undefined.Should().BeEmpty();
        await _provider
            .DidNotReceive()
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_throw_when_scoped_batch_read_arguments_are_null()
    {
        // when / then
        var nullNames = () =>
            _sut.GetAllAsync((IReadOnlyCollection<Feature>)null!, "Provider1", cancellationToken: AbortToken);
        var nullProvider = () => _sut.GetAllAsync([], null!, cancellationToken: AbortToken);

        await nullNames.Should().ThrowAsync<ArgumentNullException>();
        await nullProvider.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_publish_the_changed_name_and_scope_after_a_write()
    {
        // given
        const string featureName = "TestFeature";
        var definition = new FeatureDefinition(featureName);
        _definitionManager.FindAsync(featureName, AbortToken).Returns(definition);

        // when
        await _sut.SetAndCommitAsync(
            Feature.FromRuntimeName<string>(featureName),
            "value",
            "Provider1",
            "key1",
            cancellationToken: AbortToken
        );

        // then
        await _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(static m =>
                    m.FeatureNames.Count == 1
                    && m.FeatureNames[0] == featureName
                    && m.ProviderName == "Provider1"
                    && m.ProviderKey == "key1"
                    && m.OriginHostName == "prod/orders-7d"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_publish_every_removed_name_when_a_provider_scope_is_deleted()
    {
        // given
        _provider.DeleteAllAsync("key1", AbortToken).Returns(["Feature1", "Feature2"]);

        // when
        await _sut.DeleteAndCommitAsync("Provider1", "key1", AbortToken);

        // then
        await _provider.Received(1).DeleteAllAsync("key1", AbortToken);
        await _provider.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, AbortToken);
        await _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(static m =>
                    m.FeatureNames.Count == 2
                    && m.FeatureNames.Contains("Feature1")
                    && m.FeatureNames.Contains("Feature2")
                    && m.ProviderName == "Provider1"
                    && m.ProviderKey == "key1"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_announce_a_feature_this_scope_never_stored_when_deleting()
    {
        // given a lower provider holds Feature2, this scope holds only Feature1
        var fallbackProvider = Substitute.For<IFeatureValueProvider>();
        fallbackProvider.Name.Returns("Default");
        _valueProviderManager.ValueProviders.Returns([_provider, fallbackProvider]);
        _provider.DeleteAllAsync("key1", AbortToken).Returns(["Feature1"]);

        // when
        await _sut.DeleteAndCommitAsync("Provider1", "key1", AbortToken);

        // then Feature2 is neither cleared nor announced: nothing changed for it
        await fallbackProvider.DidNotReceiveWithAnyArgs().DeleteAllAsync((string?)default, AbortToken);
        await _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(static m => m.FeatureNames.Count == 1 && m.FeatureNames[0] == "Feature1"),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_publish_when_a_delete_removed_nothing()
    {
        // given
        _provider.DeleteAllAsync("key1", AbortToken).Returns([]);

        // when
        await _sut.DeleteAndCommitAsync("Provider1", "key1", AbortToken);

        // then
        await _bus.DidNotReceive()
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_resolve_inherited_fallback_values_in_one_batch_read_for_versioned_get()
    {
        // given
        var f1 = new FeatureDefinition("Feature1");
        var f2 = new FeatureDefinition("Feature2");
        var f3 = new FeatureDefinition("Feature3");
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(f1);
        _definitionManager.FindAsync("Feature2", AbortToken).Returns(f2);
        _definitionManager.FindAsync("Feature3", AbortToken).Returns(f3);

        var fallbackProvider = Substitute.For<IFeatureValueReadProvider>();
        fallbackProvider.Name.Returns("Default");
        _valueProviderManager.ValueProviders.Returns([_provider, fallbackProvider]);
        _provider
            .GetAllVersionedAsync(Arg.Any<IReadOnlyList<FeatureDefinition>>(), "key1", AbortToken)
            .Returns(
                new VersionedFeatureValues(
                    [
                        new FeatureValue("Feature1", "local"),
                        new FeatureValue("Feature2", null),
                        new FeatureValue("Feature3", null),
                    ],
                    "v1"
                )
            );
        fallbackProvider
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), null, AbortToken)
            .Returns([new FeatureValue("Feature2", "inherited2"), new FeatureValue("Feature3", "inherited3")]);

        // when
        var result = await _sut.GetVersionedAsync(
            [
                Feature.FromRuntimeName<string?>("Feature1"),
                Feature.FromRuntimeName<string?>("Feature2"),
                Feature.FromRuntimeName<string?>("Feature3"),
            ],
            "Provider1",
            "key1",
            fallback: true,
            AbortToken
        );

        // then
        result.Version.Should().Be("v1");
        result.Values.Should().HaveCount(3);
        result.Values[0].Value.Should().Be("local");
        result.Values[1].Value.Should().Be("inherited2");
        result.Values[2].Value.Should().Be("inherited3");
        await fallbackProvider
            .Received(1)
            .GetAllAsync(Arg.Is<FeatureDefinition[]>(a => a.Length == 2), null, AbortToken);
        await fallbackProvider.DidNotReceiveWithAnyArgs().GetOrDefaultAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_write_successfully_when_no_bus_is_registered()
    {
        // given
        const string featureName = "TestFeature";
        var definition = new FeatureDefinition(featureName);
        _definitionManager.FindAsync(featureName, AbortToken).Returns(definition);
        var busless = new FeatureManager(
            _definitionManager,
            Substitute.For<IFeatureValueStore>(),
            _valueProviderManager,
            new DefaultFeatureErrorsDescriptor(),
            _hostIdentity,
            Substitute.For<ICurrentTenant>(),
            bus: null
        );

        // when
        var act = async () =>
            await busless.SetAndCommitAsync(
                Feature.FromRuntimeName<string>(featureName),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        await _provider
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(writes =>
                    writes.Count == 1 && writes[0].Key == definition && writes[0].Value == "value"
                ),
                providerKey: null,
                AbortToken
            );
    }

    [Fact]
    public async Task should_keep_the_write_when_the_announcement_fails()
    {
        // given
        const string featureName = "TestFeature";
        var definition = new FeatureDefinition(featureName);
        _definitionManager.FindAsync(featureName, AbortToken).Returns(definition);
        _bus.PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("broker down"));

        // when
        var act = async () =>
            await _sut.SetAndCommitAsync(
                Feature.FromRuntimeName<string>(featureName),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        await _provider
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(writes =>
                    writes.Count == 1 && writes[0].Key == definition && writes[0].Value == "value"
                ),
                providerKey: null,
                AbortToken
            );
    }

    [Fact]
    public async Task should_complete_a_committed_save_when_the_caller_cancels_during_the_announcement()
    {
        // given
        const string featureName = "TestFeature";
        var definition = new FeatureDefinition(featureName);
        _definitionManager.FindAsync(featureName, Arg.Any<CancellationToken>()).Returns(definition);

        using var cts = new CancellationTokenSource();
        _bus.PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<PublishReceipt>>(async _ =>
            {
                await cts.CancelAsync();
                throw new OperationCanceledException(cts.Token);
            });

        // when
        var act = async () =>
            await _sut.SetAndCommitAsync(
                Feature.FromRuntimeName<string>(featureName),
                "value",
                "Provider1",
                providerKey: null,
                cancellationToken: cts.Token
            );

        // then the write is durable, so the announcement runs on its own token and its failure is only logged
        await act.Should().NotThrowAsync();
        await _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_write_a_batch_in_one_provider_call_and_announce_every_name_once()
    {
        // given
        var feature1 = new FeatureDefinition("Feature1");
        var feature2 = new FeatureDefinition("Feature2");
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(feature1);
        _definitionManager.FindAsync("Feature2", AbortToken).Returns(feature2);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Feature1"] = "a",
            ["Feature2"] = null,
        };

        // when
        await _sut.SetAndCommitAsync(values, "Provider1", "key1", cancellationToken: AbortToken);

        // then
        await _provider
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(writes =>
                    writes.Count == 2
                    && writes[0].Key == feature1
                    && writes[0].Value == "a"
                    && writes[1].Key == feature2
                    && writes[1].Value == null
                ),
                "key1",
                AbortToken
            );
        await _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(m =>
                    m.FeatureNames.Count == 2
                    && m.FeatureNames.Contains("Feature1")
                    && m.FeatureNames.Contains("Feature2")
                    && m.ProviderName == "Provider1"
                    && m.ProviderKey == "key1"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_write_nothing_when_a_name_in_the_batch_is_not_defined()
    {
        // given
        var feature1 = new FeatureDefinition("Feature1");
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(feature1);
        _definitionManager.FindAsync("Missing", AbortToken).Returns((FeatureDefinition?)null);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = "a", ["Missing"] = "b" };

        // when
        var act = async () => await _sut.SetAndCommitAsync(values, "Provider1", "key1", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
        await _provider
            .DidNotReceive()
            .SetAllAsync(
                Arg.Any<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            );
        await _bus.DidNotReceive()
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_write_nothing_when_a_same_named_provider_is_read_only()
    {
        // given the first "Provider1" is writable and a second one registered under the same name is not
        var feature1 = new FeatureDefinition("Feature1");
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(feature1);
        var readOnlyProvider = Substitute.For<IFeatureValueReadProvider>();
        readOnlyProvider.Name.Returns("Provider1");
        _valueProviderManager.ValueProviders.Returns([_provider, readOnlyProvider]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = "a" };

        // when
        var act = async () => await _sut.SetAndCommitAsync(values, "Provider1", "key1", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
        await _provider
            .DidNotReceive()
            .SetAllAsync(
                Arg.Any<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            );
        await _bus.DidNotReceive()
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_store_a_batch_as_given_without_reading_a_lower_provider()
    {
        // given a lower provider that already supplies one of the written values
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(new FeatureDefinition("Feature1"));
        _definitionManager.FindAsync("Feature2", AbortToken).Returns(new FeatureDefinition("Feature2"));
        _definitionManager.FindAsync("Feature3", AbortToken).Returns(new FeatureDefinition("Feature3"));
        var fallbackProvider = Substitute.For<IFeatureValueReadProvider>();
        fallbackProvider.Name.Returns("Default");
        fallbackProvider
            .GetAllAsync(Arg.Any<FeatureDefinition[]>(), null, Arg.Any<CancellationToken>())
            .Returns([new FeatureValue("Feature1", "same"), new FeatureValue("Feature2", "other")]);
        _provider
            .HandleContextAsync("Provider1", "key1", Arg.Any<CancellationToken>())
            .Returns(Substitute.For<IAsyncDisposable>());
        _valueProviderManager.ValueProviders.Returns([_provider, fallbackProvider]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Feature1"] = "same",
            ["Feature2"] = "new",
            ["Feature3"] = null,
        };

        // when
        await _sut.SetAndCommitAsync(values, "Provider1", "key1", cancellationToken: AbortToken);

        // then the equal value is stored like the other, and null still clears
        await _provider
            .Received(1)
            .SetAllAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(static writes =>
                    writes.Count == 3
                    && writes[0].Value == "same"
                    && writes[1].Value == "new"
                    && writes[2].Value == null
                ),
                "key1",
                AbortToken
            );
        await fallbackProvider.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default, AbortToken);
        await fallbackProvider.DidNotReceiveWithAnyArgs().GetOrDefaultAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_save_a_versioned_value_equal_to_the_inherited_one()
    {
        // given the level below already supplies "true"
        _definitionManager.FindAsync("Reports", AbortToken).Returns(new FeatureDefinition("Reports", "true"));
        _provider
            .HandleContextAsync("Provider1", "t1", Arg.Any<CancellationToken>())
            .Returns(Substitute.For<IAsyncDisposable>());
        _valueProviderManager.ValueProviders.Returns([_provider, new DefaultValueFeatureValueProvider()]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Reports"] = "true" };

        // when
        await _sut.SetVersionedAndCommitAsync(values, "Provider1", "t1", "current", cancellationToken: AbortToken);

        // then
        await _provider
            .Received(1)
            .SetAllVersionedAsync(
                Arg.Is<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(static writes =>
                    writes.Count == 1 && writes[0].Value == "true"
                ),
                "t1",
                "current",
                AbortToken
            );
    }

    [Fact]
    public async Task should_reject_a_write_through_a_read_only_provider()
    {
        // given
        _definitionManager.FindAsync("Reports", AbortToken).Returns(new FeatureDefinition("Reports", "true"));
        _valueProviderManager.ValueProviders.Returns([_provider, new DefaultValueFeatureValueProvider()]);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                Feature.FromRuntimeName<string>("Reports"),
                "true",
                DefaultValueFeatureValueProvider.ProviderName,
                providerKey: null,
                cancellationToken: AbortToken
            );

        // then
        (await act.Should().ThrowAsync<ConflictException>())
            .Which.Error.Should()
            .BeOfType<ConflictError>()
            .Which.Code.Should()
            .Be(FeatureErrors.Codes.FeatureProviderReadonly);
    }

    [Fact]
    public async Task should_write_and_announce_nothing_for_an_empty_batch()
    {
        // when
        await _sut.SetAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal),
            "Provider1",
            "key1",
            cancellationToken: AbortToken
        );

        // then
        await _provider
            .DidNotReceive()
            .SetAllAsync(
                Arg.Any<IReadOnlyList<KeyValuePair<FeatureDefinition, string?>>>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            );
        await _bus.DidNotReceive()
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Any<FeatureChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_report_the_missing_provider_without_naming_a_batch_feature()
    {
        // given
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(new FeatureDefinition("Feature1"));
        _definitionManager.FindAsync("Feature2", AbortToken).Returns(new FeatureDefinition("Feature2"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = "a", ["Feature2"] = "b" };

        // when
        var act = async () =>
            await _sut.SetAndCommitAsync(values, "Unregistered", "key1", cancellationToken: AbortToken);

        // then the error is about the provider, not whichever feature happened to come first
        var error = (await act.Should().ThrowAsync<ConflictException>())
            .Which.Error.Should()
            .BeOfType<ConflictError>()
            .Which;
        error.Code.Should().Be(FeatureErrors.Codes.FeatureProviderNotFound);
        error.Params.Should().NotBeNull();
        error.Params!.Should().ContainKey("providerName").WhoseValue.Should().Be("Unregistered");
        error.Params.Should().NotContainKey("featureName");
    }

    [Fact]
    public async Task should_store_and_clear_a_batch_through_a_provider_without_its_own_batch_write()
    {
        // given a provider that only implements the per-value writes, so the manager uses the interface's default
        var feature1 = new FeatureDefinition("Feature1");
        var feature2 = new FeatureDefinition("Feature2");
        var provider = new PerValueFeatureProvider();
        provider.Values["Feature2"] = "old";
        _definitionManager.FindAsync("Feature1", AbortToken).Returns(feature1);
        _definitionManager.FindAsync("Feature2", AbortToken).Returns(feature2);
        _valueProviderManager.ValueProviders.Returns([provider]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Feature1"] = "a",
            ["Feature2"] = null,
        };

        // when
        await _sut.SetAndCommitAsync(values, "PerValue", "key1", cancellationToken: AbortToken);

        // then
        provider.Values.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("Feature1", "a"));
    }

    private sealed class PerValueFeatureProvider : IFeatureValueProvider
    {
        public Dictionary<string, string> Values { get; } = [with(StringComparer.Ordinal)];

        public string Name => "PerValue";

        public Task<IAsyncDisposable> HandleContextAsync(
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(Substitute.For<IAsyncDisposable>());
        }

        public Task<string?> GetOrDefaultAsync(
            FeatureDefinition feature,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(Values.GetValueOrDefault(feature.Name));
        }

        public Task<List<FeatureValue>> GetAllAsync(
            FeatureDefinition[] features,
            string? providerKey = null,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(
                features.Select(f => new FeatureValue(f.Name, Values.GetValueOrDefault(f.Name))).ToList()
            );
        }

        public Task SetAsync(
            FeatureDefinition feature,
            string value,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Values[feature.Name] = value;

            return Task.CompletedTask;
        }

        public Task ClearAsync(
            FeatureDefinition feature,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Values.Remove(feature.Name);

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> DeleteAllAsync(
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            IReadOnlyList<string> removed = [.. Values.Keys];
            Values.Clear();

            return Task.FromResult(removed);
        }

        public Task<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>> DeleteAllAsync(
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        )
        {
            IReadOnlyList<string> removed = [.. Values.Keys];
            Values.Clear();

            return Task.FromResult<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>>(
                removed.Count == 0 ? [] : [new KeyValuePair<string?, IReadOnlyList<string>>(null, removed)]
            );
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
            string providerKeyPrefix,
            CancellationToken cancellationToken
        )
        {
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            );
        }
    }

    [Fact]
    public async Task should_read_every_store_provider_in_one_cache_call_when_batch_read_is_cached()
    {
        // given
        var cache = Substitute.For<ICache>();
        // A cache that does not say it has a memory tier, such as a decorator over a remote one.
        cache.Events.Returns(CacheEvents.NoOp);
        var store = new FeatureValueStore(
            _definitionManager,
            Substitute.For<IFeatureValueRecordRepository>(),
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns("tenant-1");
        var principal = Substitute.For<ICurrentPrincipalAccessor>();
        principal.Principal.Returns(
            new ClaimsPrincipal(
                new ClaimsIdentity(
                    [new Claim(UserClaimTypes.TenantId, "tenant-1"), new Claim(UserClaimTypes.EditionId, "edition-1")],
                    authenticationType: "test"
                )
            )
        );
        _valueProviderManager.ValueProviders.Returns([
            new TenantFeatureValueProvider(store, tenant),
            new EditionFeatureValueProvider(store, tenant, principal),
        ]);

        var fromTenant = new FeatureDefinition("FromTenant");
        var fromEdition = new FeatureDefinition("FromEdition");
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([fromTenant, fromEdition]);

        string tenantKey(string name) =>
            FeatureValueCacheItem.CalculateCacheKey(name, TenantFeatureValueProvider.ProviderName, "tenant-1");
        string editionKey(string name) =>
            FeatureValueCacheItem.CalculateCacheKey(name, EditionFeatureValueProvider.ProviderName, "edition-1");

        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), AbortToken)
            .Returns(
                new Dictionary<string, CacheValue<FeatureValueCacheItem>>(StringComparer.Ordinal)
                {
                    [tenantKey("FromTenant")] = new(new FeatureValueCacheItem("tenant-value"), hasValue: true),
                    [tenantKey("FromEdition")] = new(new FeatureValueCacheItem(null), hasValue: true),
                    [editionKey("FromTenant")] = new(new FeatureValueCacheItem(null), hasValue: true),
                    [editionKey("FromEdition")] = new(new FeatureValueCacheItem("edition-value"), hasValue: true),
                }
            );

        // when
        var result = await _sut.GetAllAsync(
            [
                .. new HashSet<string>(StringComparer.Ordinal) { "FromTenant", "FromEdition" }.Select(
                    Feature.FromRuntimeName<string?>
                ),
            ],
            AbortToken
        );

        // then
        result["FromTenant"].Value.Should().Be("tenant-value");
        result["FromTenant"].Provider!.Name.Should().Be(TenantFeatureValueProvider.ProviderName);
        result["FromEdition"].Value.Should().Be("edition-value");
        result["FromEdition"].Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
        await cache.ReceivedWithAnyArgs(1).GetAllAsync<FeatureValueCacheItem>(default!, AbortToken);
        await cache.DidNotReceiveWithAnyArgs().GetAsync<FeatureValueCacheItem>(default!, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_no_provider_after_the_one_that_answers_when_the_cache_has_an_in_process_tier(
        bool batch
    )
    {
        // given the tenant overrides the feature, so no read ever fills the edition's entry
        var cache = Substitute.For<ICache>();
        var events = Substitute.For<ICacheEvents>();
        cache.Events.Returns(events);
        var store = new FeatureValueStore(
            _definitionManager,
            Substitute.For<IFeatureValueRecordRepository>(),
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns("tenant-1");
        _valueProviderManager.ValueProviders.Returns([
            new TenantFeatureValueProvider(store, tenant),
            new EditionFeatureValueProvider(store, tenant),
        ]);
        var feature = new FeatureDefinition("Feature");
        _definitionManager.FindAsync("Feature", AbortToken).Returns(feature);
        _definitionManager.GetFeaturesAsync(AbortToken).Returns([feature]);
        var tenantKey = FeatureValueCacheItem.CalculateCacheKey(
            "Feature",
            TenantFeatureValueProvider.ProviderName,
            "tenant-1"
        );
        cache
            .GetAsync<FeatureValueCacheItem>(tenantKey, AbortToken)
            .Returns(new CacheValue<FeatureValueCacheItem>(new FeatureValueCacheItem("tenant-value"), hasValue: true));

        // when
        var result = batch
            ? (
                await _sut.GetAllAsync(
                    [
                        .. new HashSet<string>(StringComparer.Ordinal) { "Feature" }.Select(
                            Feature.FromRuntimeName<string?>
                        ),
                    ],
                    AbortToken
                )
            )["Feature"]
            : await _sut.GetValueAsync(Feature.FromRuntimeName<string?>("Feature"), cancellationToken: AbortToken);

        // then
        result.Value.Should().Be("tenant-value");
        result.Provider!.Name.Should().Be(TenantFeatureValueProvider.ProviderName);
        cache
            .ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name.StartsWith("Get", StringComparison.Ordinal))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_refuse_a_write_through_a_provider_the_feature_excludes()
    {
        // given - a seat count only the plan sets must not take a tenant value that overrides the plan
        var seats = new FeatureDefinition("Billing.Seats");
        seats.Providers.Add("Edition");
        _definitionManager.FindAsync("Billing.Seats", AbortToken).Returns(seats);
        var tenant = Substitute.For<IFeatureValueProvider>();
        tenant.Name.Returns("Tenant");
        _valueProviderManager.ValueProviders.Returns([tenant]);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                Feature.FromRuntimeName<string>("Billing.Seats"),
                "500",
                "Tenant",
                "tenant-1",
                cancellationToken: AbortToken
            );

        // then
        var error = (await act.Should().ThrowExactlyAsync<ConflictException>()).Which.Error;
        error.Code.Should().Be(FeatureErrors.Codes.FeatureProviderNotAllowed);
        await tenant.DidNotReceiveWithAnyArgs().SetAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_not_use_a_default_the_feature_excludes()
    {
        // given a default that is on, and a provider list that leaves the default out
        var export = new FeatureDefinition("Export", "true");
        export.Providers.Add("Edition");
        _definitionManager.FindAsync("Export", AbortToken).Returns(export);
        var edition = Substitute.For<IFeatureValueProvider>();
        edition.Name.Returns("Edition");
        edition.GetOrDefaultAsync(export, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var defaults = Substitute.For<IFeatureValueReadProvider>();
        defaults.Name.Returns(FeatureValueProviderNames.DefaultValue);
        defaults.GetOrDefaultAsync(export, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("true");
        _valueProviderManager.ValueProviders.Returns([edition, defaults]);
        var key = Feature.FromRuntimeName<bool>("Export");

        // when
        var restricted = async () => await _sut.GetAsync(key, AbortToken);

        // then the feature stays off, and listing the provider turns the default on
        (await _sut.IsEnabledAsync(key, AbortToken)).Should().BeFalse();
        await restricted.Should().ThrowAsync<InvalidOperationException>().WithMessage("*list 'DefaultValue'*");
        export.Providers.Add(FeatureValueProviderNames.DefaultValue);
        (await _sut.GetAsync(key, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_ignore_a_value_from_a_provider_the_feature_excludes_on_read()
    {
        // given
        var seats = new FeatureDefinition("Billing.Seats");
        seats.Providers.Add("Edition");
        _definitionManager.FindAsync("Billing.Seats", AbortToken).Returns(seats);
        var tenant = Substitute.For<IFeatureValueProvider>();
        tenant.Name.Returns("Tenant");
        tenant.GetOrDefaultAsync(seats, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("500");
        var edition = Substitute.For<IFeatureValueProvider>();
        edition.Name.Returns("Edition");
        edition.GetOrDefaultAsync(seats, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("10");
        _valueProviderManager.ValueProviders.Returns([tenant, edition]);

        // when
        var result = await _sut.GetValueAsync(
            Feature.FromRuntimeName<string?>("Billing.Seats"),
            cancellationToken: AbortToken
        );

        // then
        result.Value.Should().Be("10");
    }

    [Fact]
    public async Task should_follow_the_current_definition_when_its_provider_rules_change_between_reads()
    {
        // given: a definition a dynamic reload can replace, or code can change in place
        var seats = new FeatureDefinition("Billing.Seats");
        _definitionManager.FindAsync("Billing.Seats", AbortToken).Returns(seats);
        IFeatureValueReadProvider[] providers = [_ReadProvider("Tenant", "500"), _ReadProvider("Edition", "10")];
        _valueProviderManager.ValueProviders.Returns(providers);
        var before = await _sut.GetValueAsync(
            Feature.FromRuntimeName<string?>("Billing.Seats"),
            cancellationToken: AbortToken
        );

        // when: the same definition stops accepting the tenant provider
        seats.Providers.Add("Edition");
        var changed = await _sut.GetValueAsync(
            Feature.FromRuntimeName<string?>("Billing.Seats"),
            cancellationToken: AbortToken
        );

        // when: a reload publishes a new definition under the name that accepts every provider again
        _definitionManager.FindAsync("Billing.Seats", AbortToken).Returns(new FeatureDefinition("Billing.Seats"));
        var reloaded = await _sut.GetValueAsync(
            Feature.FromRuntimeName<string?>("Billing.Seats"),
            cancellationToken: AbortToken
        );

        // then
        before.Value.Should().Be("500");
        changed.Value.Should().Be("10");
        reloaded.Value.Should().Be("500");
    }

    [Theory]
    [InlineData("Edition", true, "10")]
    [InlineData("Edition", false, null)]
    [InlineData("Default", false, "10")]
    [InlineData("Missing", true, null)]
    [InlineData("Missing", false, null)]
    public async Task should_read_from_the_named_provider_down_and_stop_at_it_without_fallback(
        string providerName,
        bool fallback,
        string? expected
    )
    {
        // given
        _definitionManager.FindAsync("Billing.Seats", AbortToken).Returns(new FeatureDefinition("Billing.Seats"));
        IFeatureValueReadProvider[] providers =
        [
            _ReadProvider("Tenant", "500"),
            _ReadProvider("Edition", null),
            _ReadProvider("Default", "10"),
        ];
        _valueProviderManager.ValueProviders.Returns(providers);

        // when
        var result = await _sut.GetValueAsync(
            Feature.FromRuntimeName<string?>("Billing.Seats"),
            providerName,
            null,
            fallback,
            AbortToken
        );

        // then
        result.Value.Should().Be(expected);
    }

    [Fact]
    public async Task should_publish_resolved_provider_key_for_ambient_tenant_and_edition_writes()
    {
        // given — Tenant and Edition providers resolving ambient keys, plus a keyless custom store provider
        const string featureName = "Reports";
        _definitionManager.FindAsync(featureName, AbortToken).Returns(new FeatureDefinition(featureName));
        var store = Substitute.For<IFeatureValueStore>();
        store
            .SetAllVersionedAsync(
                Arg.Any<IReadOnlyDictionary<string, string?>>(),
                FeatureValueProviderNames.Tenant,
                "tenant-a",
                "v1",
                AbortToken
            )
            .Returns("v2");
        store.DeleteAsync("CustomKeyless", providerKey: null, AbortToken).Returns([featureName]);

        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns("tenant-a");
        var editionResolver = Substitute.For<ITenantEditionResolver>();
        editionResolver.GetEditionIdAsync("tenant-a", AbortToken).Returns("pro");

        var tenantProvider = new TenantFeatureValueProvider(store, currentTenant);
        var editionProvider = new EditionFeatureValueProvider(
            store,
            currentTenant,
            principalAccessor: null,
            editionResolver: editionResolver
        );
        var keylessProvider = new KeylessStoreFeatureValueProvider(store);

        _valueProviderManager.ValueProviders.Returns([tenantProvider, editionProvider, keylessProvider]);

        var published = new List<FeatureChangedMessage>();
        _ = _bus.PublishAsync(
            FeatureTopics.Changed,
            Arg.Do<FeatureChangedMessage>(published.Add),
            Arg.Any<PublishOptions>(),
            Arg.Any<CancellationToken>()
        );

        // when
        await _sut.SetAndCommitAsync(
            Feature.FromRuntimeName<string>(featureName),
            "true",
            FeatureValueProviderNames.Tenant,
            providerKey: null,
            cancellationToken: AbortToken
        );
        await _sut.SetVersionedAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [featureName] = "false" },
            FeatureValueProviderNames.Tenant,
            providerKey: null,
            expectedVersion: "v1",
            cancellationToken: AbortToken
        );
        await _sut.SetAndCommitAsync(
            Feature.FromRuntimeName<string>(featureName),
            "true",
            FeatureValueProviderNames.Edition,
            providerKey: null,
            cancellationToken: AbortToken
        );
        await _sut.SetAndCommitAsync(
            Feature.FromRuntimeName<string>(featureName),
            "true",
            "CustomKeyless",
            providerKey: "ignored",
            cancellationToken: AbortToken
        );
        await _sut.DeleteAndCommitAsync("CustomKeyless", "ignored", AbortToken);

        // then — each message carries the resolved key written to the store, and the edition resolver runs once
        published
            .Select(m => (m.ProviderName, m.ProviderKey))
            .Should()
            .Equal(
                (FeatureValueProviderNames.Tenant, "tenant-a"),
                (FeatureValueProviderNames.Tenant, "tenant-a"),
                (FeatureValueProviderNames.Edition, "pro"),
                ("CustomKeyless", null),
                ("CustomKeyless", null)
            );
        await editionResolver.Received(1).GetEditionIdAsync("tenant-a", AbortToken);
    }

    private sealed class KeylessStoreFeatureValueProvider(IFeatureValueStore store) : StoreFeatureValueProvider(store)
    {
        public override string Name => "CustomKeyless";

        protected override string? NormalizeProviderKey(string? providerKey) => null;
    }

    private static IFeatureValueProvider _ReadProvider(string name, string? value)
    {
        var provider = Substitute.For<IFeatureValueProvider>();
        provider.Name.Returns(name);
        provider
            .GetOrDefaultAsync(Arg.Any<FeatureDefinition>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(value);

        return provider;
    }
}
