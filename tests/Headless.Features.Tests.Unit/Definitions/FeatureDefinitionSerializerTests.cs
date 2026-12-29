// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless;
using Headless.Features;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests.Definitions;

public sealed class FeatureDefinitionSerializerTests : TestBase
{
    private readonly FeatureDefinitionSerializer _sut;

    public FeatureDefinitionSerializerTests()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _sut = new FeatureDefinitionSerializer(guidGenerator, Options.Create(new FeaturesStorageOptions()));
    }

    [Fact]
    public void should_match_the_stored_records_after_a_storage_round_trip_of_their_extra_properties()
    {
        // given — properties the store reads back as other CLR types (an int as a long, an enum as its name, an array
        // as JSON)
        var group = new FeatureGroupDefinition("Billing");
        group["Order"] = 5;
        group["Kind"] = DayOfWeek.Monday;
        var feature = group.AddChild(Feature.FromRuntimeName<string?>("Invoices"), null);
        feature["Group"] = "Billing";
        feature["Tags"] = new[] { "a", "b" };
        var groupRecord = _sut.Serialize(group);
        var featureRecord = _sut.Serialize(feature, group);
        var storedGroup = _sut.Serialize(group);
        var storedFeature = _sut.Serialize(feature, group);
        _ReplaceWithStoredBag(storedGroup);
        _ReplaceWithStoredBag(storedFeature);

        // when
        var sameGroup = groupRecord.HasSameData(storedGroup);
        var sameFeature = featureRecord.HasSameData(storedFeature);

        // then — otherwise every seed rewrites the definitions and seed verification reports the store stale forever
        sameGroup.Should().BeTrue();
        sameFeature.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Custom,A")]
    public void should_refuse_blank_or_separator_provider_name_and_name_the_feature(string? badProvider)
    {
        // given
        var group = new FeatureGroupDefinition("Billing");
        var feature = group.AddChild(Feature.FromRuntimeName<string?>("Billing.Invoices"), null);
        feature.Providers.Add("Tenant");
        feature.Providers.Add(badProvider!);

        // when
        var act = () => _sut.Serialize(feature, group);

        // then
        if (badProvider is null)
        {
            act.Should().Throw<ArgumentNullException>().WithMessage("*Billing.Invoices*");
        }
        else
        {
            act.Should().Throw<ArgumentException>().WithMessage("*Billing.Invoices*");
        }
    }

    [Fact]
    public void should_require_non_nullable_display_name_on_feature_definition_record_constructor()
    {
        // given
        var ctor = typeof(FeatureDefinitionRecord).GetConstructors().Single(static c => c.GetParameters().Length > 0);
        var displayNameParam = ctor.GetParameters()
            .Single(static p => string.Equals(p.Name, "displayName", StringComparison.Ordinal));

        // when
        var nullability = new System.Reflection.NullabilityInfoContext().Create(displayNameParam);

        // then
        displayNameParam.HasDefaultValue.Should().BeFalse();
        nullability.ReadState.Should().Be(System.Reflection.NullabilityState.NotNull);
    }

    private static void _ReplaceWithStoredBag(IHasExtraProperties record)
    {
        var json = JsonSerializer.Serialize(record.ExtraProperties, JsonConstants.DefaultStorageJsonOptions);
        record.ExtraProperties.Clear();

        foreach (
            var (key, value) in JsonSerializer.Deserialize<ExtraProperties>(
                json,
                JsonConstants.DefaultStorageJsonOptions
            ) ?? []
        )
        {
            record.ExtraProperties[key] = value;
        }
    }
}
