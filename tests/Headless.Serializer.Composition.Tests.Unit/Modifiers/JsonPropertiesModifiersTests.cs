// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Serializer;
using Headless.Serializer.Modifiers;

namespace Tests.Modifiers;

public sealed class JsonPropertiesModifiersTests
{
    [Fact]
    public void should_ignore_reference_and_boxed_value_type_properties()
    {
        // given
        Expression<Func<ModifierModel, object>> boxedValueSelector = x => x.Count;
        var options = _CreateOptions(
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(x => x.Name),
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(boxedValueSelector)
        );
        var model = new ModifierModel
        {
            Name = "Hidden",
            Count = 7,
            Kept = "Visible",
        };

        // when
        var json = JsonSerializer.Serialize(model, options);

        // then
        json.Should().Contain("\"Kept\":\"Visible\"");
        json.Should().NotContain("\"Name\"");
        json.Should().NotContain("\"Count\"");
    }

    [Fact]
    public void should_include_non_public_setters_for_reference_and_boxed_value_type_properties()
    {
        // given
        Expression<Func<ModifierModel, object>> boxedPrivateNumber = x => x.PrivateNumber;
        var options = _CreateOptions(
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x => x.PrivateText),
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(boxedPrivateNumber),
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x => x.ProtectedText),
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x => x.InternalText)
        );
        const string json =
            """{"PrivateText":"secret","PrivateNumber":42,"ProtectedText":"prot","InternalText":"intern"}""";

        // when
        var result = JsonSerializer.Deserialize<ModifierModel>(json, options);

        // then
        result.Should().NotBeNull();
        result!.PrivateText.Should().Be("secret");
        result.PrivateNumber.Should().Be(42);
        result.ProtectedText.Should().Be("prot");
        result.InternalText.Should().Be("intern");
    }

    [Fact]
    public void should_include_base_class_private_setter_on_derived_type()
    {
        // given
        var options = _CreateOptions(
            JsonPropertiesModifiers<DerivedModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x =>
                x.BasePrivateSecret
            )
        );
        const string json = """{"BasePrivateSecret":"from-base","DerivedLabel":"child"}""";

        // when
        var result = JsonSerializer.Deserialize<DerivedModifierModel>(json, options);

        // then
        result.Should().NotBeNull();
        result!.BasePrivateSecret.Should().Be("from-base");
        result.DerivedLabel.Should().Be("child");
    }

    [Fact]
    public void should_be_no_op_for_getter_only_properties()
    {
        // given
        var options = _CreateOptions(
            JsonPropertiesModifiers<DerivedModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x =>
                x.DerivedComputed
            ),
            JsonPropertiesModifiers<DerivedModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(x =>
                x.BaseComputed
            )
        );
        const string json = """{"DerivedComputed":"ignored","BaseComputed":"ignored","DerivedLabel":"kept"}""";

        // when
        var result = JsonSerializer.Deserialize<DerivedModifierModel>(json, options);

        // then
        result.Should().NotBeNull();
        result!.DerivedComputed.Should().Be("derived-fixed");
        result.BaseComputed.Should().Be("base-fixed");
        result.DerivedLabel.Should().Be("kept");
    }

    [Fact]
    public void should_ignore_a_field_when_the_options_include_fields()
    {
        // given
        var options = _CreateOptions(
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(x => x.PublicField)
        );
        options.IncludeFields = true;
        var model = new ModifierModel { PublicField = "Hidden", Kept = "Visible" };

        // when
        var json = JsonSerializer.Serialize(model, options);

        // then
        json.Should().Contain("\"Kept\":\"Visible\"");
        json.Should().NotContain("\"PublicField\"");
    }

    [Fact]
    public void should_throw_argument_exception_when_the_selector_is_not_a_direct_member()
    {
        // given
        Expression<Func<ModifierModel, string>> methodSelector = x => x.GetLabel();
        Expression<Func<ModifierModel, int>> constantSelector = x => 42;
        Expression<Func<ModifierModel, string>> nestedSelector = x => x.Nested.Label;

        // when
        var ignoreMethod = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(methodSelector);
        var ignoreConstant = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(constantSelector);
        var ignoreNested = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction(nestedSelector);
        var ignoreNull = () => JsonPropertiesModifiers<ModifierModel>.CreateIgnorePropertyModifyAction<string>(null!);

        var includeMethod = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(methodSelector);
        var includeConstant = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(constantSelector);
        var includeNested = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction(nestedSelector);
        var includeNull = () =>
            JsonPropertiesModifiers<ModifierModel>.CreateIncludeNonPublicPropertiesModifyAction<string>(null!);

        // then
        ignoreMethod.Should().Throw<ArgumentException>();
        ignoreConstant.Should().Throw<ArgumentException>();
        ignoreNested.Should().Throw<ArgumentException>();
        ignoreNull.Should().Throw<ArgumentNullException>();

        includeMethod.Should().Throw<ArgumentException>();
        includeConstant.Should().Throw<ArgumentException>();
        includeNested.Should().Throw<ArgumentException>();
        includeNull.Should().Throw<ArgumentNullException>();
    }

    private static JsonSerializerOptions _CreateOptions(
        params Action<System.Text.Json.Serialization.Metadata.JsonTypeInfo>[] actions
    )
    {
        var modifierOptions = new JsonSerializerModifiersOptions();

        foreach (var action in actions)
        {
            modifierOptions.Modifiers.Add(action);
        }

        return new JsonSerializerOptions { TypeInfoResolver = new SystemJsonTypeInfoResolver(modifierOptions) };
    }

    private class BaseModifierModel
    {
        public string? BasePrivateSecret { get; private set; }

        public string? ProtectedText { get; protected set; }

        public string BaseComputed => "base-fixed";
    }

    private sealed class DerivedModifierModel : BaseModifierModel
    {
        public string? DerivedLabel { get; init; }

        public string DerivedComputed => "derived-fixed";
    }

    private sealed class NestedModel
    {
        public string Label { get; init; } = string.Empty;
    }

    private sealed class ModifierModel : BaseModifierModel
    {
        public string PublicField = string.Empty;

        public string? Name { get; init; }

        public int Count { get; init; }

        public string? Kept { get; init; }

        public string? PrivateText { get; private set; }

        public int PrivateNumber { get; private set; }

        public string? InternalText { get; internal set; }

        public NestedModel Nested { get; init; } = new();

        public string GetLabel() => Kept ?? string.Empty;
    }
}
