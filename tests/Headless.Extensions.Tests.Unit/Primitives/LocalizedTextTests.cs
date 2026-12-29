// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Headless;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class LocalizedTextTests : TestBase
{
    [Fact]
    public void should_create_empty_instance_when_no_non_blank_translations()
    {
        LocalizedText.Empty.IsEmpty.Should().BeTrue();
        LocalizedText.Empty.Count.Should().Be(0);
        LocalizedText.Empty.ToJson().Should().Be("{}");
        LocalizedText.Empty.ToSearchText().Should().BeEmpty();

        var fromBlank = LocalizedText.Create(("en", "   "), ("ar", null), ("fr", ""));
        fromBlank.Should().BeSameAs(LocalizedText.Empty);
    }

    [Fact]
    public void should_normalize_culture_keys_and_order_deterministically()
    {
        var text = LocalizedText.Create(("EN", "Coffee"), ("ar-eg", "قهوة"), ("zh-hans-cn", "咖啡"));

        text.Keys.Should().Equal("ar-EG", "en", "zh-Hans-CN");
        text["AR-EG"].Should().Be("قهوة");
        text["en"].Should().Be("Coffee");
        text.ContainsKey("ZH-HANS-CN").Should().BeTrue();
        text.ContainsKey(CultureInfo.GetCultureInfo("ar-EG")).Should().BeTrue();
        text.TryGetValue(CultureInfo.GetCultureInfo("en"), out var en).Should().BeTrue();
        en.Should().Be("Coffee");
    }

    [Fact]
    public void should_reject_duplicate_and_malformed_culture_keys()
    {
        var duplicate = () => LocalizedText.Create(("en", "One"), ("EN", "Two"));
        duplicate.Should().Throw<ArgumentException>();

        var duplicateFromDict = () => new LocalizedText([new("ar-eg", "أول"), new("AR-EG", "ثاني")]);
        duplicateFromDict.Should().Throw<ArgumentException>();

        foreach (var invalid in new[] { "", "   ", " en", "en ", "ar_EG", "en--US", "-en", "en-", "en US", "ar$EG" })
        {
            var act = () => LocalizedText.FromSingle(invalid, "value");
            act.Should().Throw<ArgumentException>($"'{invalid}' is not a valid BCP-47 culture tag");
        }
    }

    [Fact]
    public void should_support_immutable_with_without_and_merge()
    {
        var original = LocalizedText.Create(("en", "Coffee"));

        var withArabic = original.With("ar", "قهوة");
        original.Count.Should().Be(1);
        withArabic.Count.Should().Be(2);
        withArabic["ar"].Should().Be("قهوة");

        // Unchanged update returns same instance
        withArabic.With("AR", "قهوة").Should().BeSameAs(withArabic);

        // Blank value removes entry
        var removedViaWith = withArabic.With("ar", "   ");
        removedViaWith.Equals(original).Should().BeTrue();

        // Without absent key returns same instance
        original.Without("fr").Should().BeSameAs(original);
        original.Without("EN").Should().BeSameAs(LocalizedText.Empty);

        // Merge lets other win on conflict
        var merged = withArabic.Merge(LocalizedText.Create(("en", "Espresso"), ("fr", "Café")));
        merged["en"].Should().Be("Espresso");
        merged["ar"].Should().Be("قهوة");
        merged["fr"].Should().Be("Café");
    }

    [Fact]
    public void should_pick_walking_parent_chain_ignoring_ambient_ui_culture()
    {
        var text = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee"));

        using (CultureHelper.Use("en-US", "en-US"))
        {
            text.Pick("ar-SA", defaultCulture: "en").Should().Be("قهوة");
            text.Pick(CultureInfo.GetCultureInfo("ar-SA"), CultureInfo.GetCultureInfo("en")).Should().Be("قهوة");
        }

        using (CultureHelper.Use("ar-EG", "ar-EG"))
        {
            text.Pick("en-GB", defaultCulture: "ar").Should().Be("Coffee");
        }
    }

    [Fact]
    public void should_fall_back_through_default_culture_and_deterministic_any_value()
    {
        var text = LocalizedText.Create(("en", "Coffee"), ("ar", "قهوة"));

        text.Pick("fr-FR", defaultCulture: "en-US").Should().Be("Coffee");
        text.Pick("fr-FR", defaultCulture: "de", fallbackToAny: true).Should().Be("قهوة");
        text.Pick("fr-FR", defaultCulture: "de", fallbackToAny: false).Should().BeNull();
        LocalizedText.Empty.Pick("en", defaultCulture: "ar", fallbackToAny: true).Should().BeNull();
    }

    [Fact]
    public void should_walk_multi_level_parent_chain()
    {
        var text = LocalizedText.Create(("zh-Hans", "咖啡"), ("en", "Coffee"));

        text.Pick("zh-Hans-CN", defaultCulture: "en").Should().Be("咖啡");
        LocalizedText
            .GetFallbackChain("zh-Hans-CN", "en-US")
            .Should()
            .Equal("zh-Hans-CN", "zh-Hans", "zh", "en-US", "en");
        LocalizedText.GetFallbackChain("ar-EG", "ar").Should().Equal("ar-EG", "ar");
    }

    [Fact]
    public void should_reject_invariant_culture_in_pick_and_fallback_chain()
    {
        var text = LocalizedText.FromSingle("en", "Coffee");

        var pickInvariant = () => text.Pick(CultureInfo.InvariantCulture);
        pickInvariant.Should().Throw<ArgumentException>();

        var defaultInvariant = () => text.Pick(CultureInfo.GetCultureInfo("en"), CultureInfo.InvariantCulture);
        defaultInvariant.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_flatten_to_deterministic_deduplicated_search_text()
    {
        var a = LocalizedText.Create(("en", "  Cairo  "), ("ar", "القاهرة"), ("fr", "cairo"));
        var b = LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo"));

        a.ToSearchText().Should().Be("القاهرة Cairo");
        b.ToSearchText().Should().Be("القاهرة Cairo");
    }

    [Fact]
    public void should_have_order_independent_value_equality_and_hash_code()
    {
        var a = LocalizedText.Create(("en", "Coffee"), ("ar-eg", "قهوة"));
        var b = LocalizedText.Create(("AR-EG", "قهوة"), ("EN", "Coffee"));
        var c = LocalizedText.Create(("en", "Tea"), ("ar-EG", "قهوة"));

        a.Equals(b).Should().BeTrue();
        (a == b).Should().BeTrue();
        (a != b).Should().BeFalse();
        a.GetHashCode().Should().Be(b.GetHashCode());

        a.Equals(c).Should().BeFalse();
        (a != c).Should().BeTrue();
    }

    [Fact]
    public void should_round_trip_flat_json_across_relaxed_and_default_options()
    {
        var original = LocalizedText.Create(("en", "Coffee"), ("ar", "قهوة"));
        var relaxedOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        var directJson = original.ToJson();
        directJson.Should().Be("{\"ar\":\"قهوة\",\"en\":\"Coffee\"}");
        LocalizedText.Parse(directJson).Equals(original).Should().BeTrue();

        var webJson = JsonSerializer.Serialize(original, relaxedOptions);
        webJson.Should().Be("{\"ar\":\"قهوة\",\"en\":\"Coffee\"}");
        JsonSerializer.Deserialize<LocalizedText>(webJson, relaxedOptions)!.Equals(original).Should().BeTrue();

        var defaultJson = JsonSerializer.Serialize(original);
        JsonSerializer.Deserialize<LocalizedText>(defaultJson)!.Equals(original).Should().BeTrue();
    }

    [Fact]
    public void should_omit_blank_and_null_entries_and_reject_invalid_json_on_deserialize()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var parsed = LocalizedText.Parse("{\"ar\":\"  \",\"fr\":null,\"en\":\"Coffee\"}");
        parsed.Equals(LocalizedText.FromSingle("en", "Coffee")).Should().BeTrue();

        LocalizedText.FromJson(null).Should().BeNull();
        LocalizedText.FromJson("   ").Should().BeNull();
        LocalizedText.FromJson("{}").Should().BeSameAs(LocalizedText.Empty);

        var dto = JsonSerializer.Deserialize<SampleDto>("{\"name\":null}", options);
        dto!.Name.Should().BeNull();

        foreach (
            var badJson in new[]
            {
                "[]",
                "\"hello\"",
                "{\"en\":123}",
                "{\"en\":\"A\",\"EN\":\"B\"}",
                "{\"bad key\":\"A\"}",
                "{\"\":\"A\"}",
            }
        )
        {
            var act = () => JsonSerializer.Deserialize<LocalizedText>(badJson, options);
            act.Should().Throw<JsonException>($"invalid JSON '{badJson}' must fail deserialization");
        }
    }

    [Fact]
    public void should_return_false_for_blank_keys_on_dictionary_lookups()
    {
        var text = LocalizedText.FromSingle("en", "Coffee");

        text.Should().NotContainKey("");
        text.Should().NotContainKey("   ");
        text.TryGetValue("", out var emptyValue).Should().BeFalse();
        emptyValue.Should().BeNull();
        text.TryGetValue("   ", out var blankValue).Should().BeFalse();
        blankValue.Should().BeNull();
    }

    [Fact]
    public void should_not_populate_process_culture_cache_for_synthetic_tags()
    {
        // given - unique synthetic BCP-47 tags not known to the runtime
        const string parseTag = "aa-Qaaa-x1";
        const string chainTag = "aa-Qaaa-x2";

        // when
        var parsed = LocalizedText.Parse($$"""{"{{parseTag}}":"value"}""");
        var chain = LocalizedText.GetFallbackChain(chainTag);

        // then - CultureInfo's global cache must not gain entries for synthetic tags
        _ = CultureInfo.GetCultureInfo("en");
        var cacheField = typeof(CultureInfo).GetField(
            "s_cachedCulturesByName",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
        );
        cacheField.Should().NotBeNull();
        var cache = cacheField!.GetValue(null) as Dictionary<string, CultureInfo>;
        cache.Should().NotBeNull();

        lock (cache!)
        {
            cache.Should().NotContainKey(parseTag.ToLowerInvariant());
            cache.Should().NotContainKey(chainTag.ToLowerInvariant());
        }

        // structural canonicalization and fallback still work
        parsed.Keys.Should().Equal("aa-Qaaa-x1");
        chain.Should().Equal("aa-Qaaa-x2", "aa-Qaaa", "aa");
    }

    private sealed class SampleDto
    {
        public LocalizedText? Name { get; set; }
    }
}
