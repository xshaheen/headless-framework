using Headless.Reflection;

namespace Tests.Reflections;

public sealed class ObjectPropertiesHelperTests
{
    private sealed class TestClass
    {
        public string? Name { get; set; }

        public int Age { get; private init; }

        [IgnoreMe]
        public string? IgnoredProperty { get; set; }

        public string ReadOnlyProp => "readonly";

        public string InitOnlyProp { get; init; } = string.Empty;

        public static string StaticProp { get; set; } = string.Empty;

        public string this[int index] => "indexed";
    }

    private struct TestStruct
    {
        public string? Name { get; set; }
    }

    [AttributeUsage(AttributeTargets.Property)]
    private sealed class IgnoreMeAttribute : Attribute;

    [Fact]
    public void should_set_public_property_successfully()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetProperty(obj, x => x.Name, () => "John");

        // then
        result.Should().BeTrue();
        obj.Name.Should().Be("John");
    }

    [Fact]
    public void should_set_private_property_successfully()
    {
        // given
        var obj = new TestClass();

        // when
        ObjectPropertiesHelper.TrySetProperty(obj, x => x.Age, _ => 42);

        // then
        obj.Age.Should().Be(42);
    }

    [Fact]
    public void should_set_property_when_the_selector_boxes_the_value()
    {
        // given - the compiler wraps the member access in a Convert node, because the selector returns object
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetProperty<TestClass, object>(obj, x => x.Age, () => 42);

        // then
        result.Should().BeTrue();
        obj.Age.Should().Be(42);
    }

    [Fact]
    public void should_not_set_property_with_ignored_attribute()
    {
        // given
        var obj = new TestClass();

        // when
        ObjectPropertiesHelper.TrySetProperty(
            obj,
            x => x.IgnoredProperty,
            () => "IgnoredValue",
            typeof(IgnoreMeAttribute)
        );

        // then
        obj.IgnoredProperty.Should().BeNull();
    }

    [Fact]
    public void should_set_property_from_a_direct_value()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(obj, nameof(TestClass.Name), "John");

        // then
        result.Should().BeTrue();
        obj.Name.Should().Be("John");
    }

    [Fact]
    public void should_set_private_property_from_a_direct_value()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(obj, nameof(TestClass.Age), 42);

        // then
        result.Should().BeTrue();
        obj.Age.Should().Be(42);
    }

    [Fact]
    public void should_not_set_direct_value_on_property_with_ignored_attribute()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(
            obj,
            nameof(TestClass.IgnoredProperty),
            "IgnoredValue",
            typeof(IgnoreMeAttribute)
        );

        // then
        result.Should().BeFalse();
        obj.IgnoredProperty.Should().BeNull();
    }

    [Fact]
    public void should_not_set_a_property_that_carries_only_one_of_the_ignored_attributes()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(
            obj,
            nameof(TestClass.IgnoredProperty),
            "IgnoredValue",
            typeof(ObsoleteAttribute),
            typeof(IgnoreMeAttribute)
        );

        // then
        result.Should().BeFalse();
        obj.IgnoredProperty.Should().BeNull();
    }

    [Fact]
    public void should_set_a_property_of_a_boxed_struct_in_place()
    {
        // given
        object boxed = new TestStruct();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(boxed, nameof(TestStruct.Name), "John");

        // then - the box itself changes, not a copy of it
        result.Should().BeTrue();
        ((TestStruct)boxed).Name.Should().Be("John");
    }

    [Fact]
    public void should_report_failure_when_setting_a_direct_value_on_a_missing_property()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyValue(obj, "NoSuchProperty", "value");

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_set_nullable_property_to_null()
    {
        // given
        var obj = new TestClass { Name = "Initial" };

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyToNull(obj, nameof(TestClass.Name));

        // then
        result.Should().BeTrue();
        obj.Name.Should().BeNull();
    }

    [Fact]
    public void should_not_throw_when_setting_already_null_property_to_null()
    {
        // given
        var obj = new TestClass();

        // when
        Action act = () => ObjectPropertiesHelper.TrySetPropertyToNull(obj, nameof(TestClass.Name));

        // then
        act.Should().NotThrow();
        obj.Name.Should().BeNull();
    }

    [Fact]
    public void should_ignore_non_nullable_property_when_setting_null()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetPropertyToNull(obj, "Age");

        // then
        result.Should().BeFalse();
        obj.Age.Should().Be(0); // unchanged
    }

    [Fact]
    public void should_not_throw_for_non_existent_property()
    {
        // given
        var obj = new TestClass();

        // when
        Action act = () => ObjectPropertiesHelper.TrySetPropertyToNull(obj, "NonExistentProperty");

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void should_not_set_readonly_property()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetProperty(obj, x => x.ReadOnlyProp, () => "NewValue");

        // then
        result.Should().BeFalse();
        obj.ReadOnlyProp.Should().Be("readonly"); // unchanged
    }

    [Fact]
    public void should_set_init_only_property()
    {
        // given
        var obj = new TestClass { InitOnlyProp = "Original" };

        // when
        ObjectPropertiesHelper.TrySetProperty(obj, x => x.InitOnlyProp, () => "Changed");

        // then
        obj.InitOnlyProp.Should().Be("Changed");
    }

    [Fact]
    public void should_set_static_property()
    {
        // given
        TestClass.StaticProp = "Original";

        // when
        ObjectPropertiesHelper.TrySetProperty(new TestClass(), x => TestClass.StaticProp, () => "Updated");

        // then
        TestClass.StaticProp.Should().Be("Updated");
    }

    [Fact]
    public void should_not_set_indexer_property()
    {
        // given
        var obj = new TestClass();

        // when
        var result = ObjectPropertiesHelper.TrySetProperty(obj, x => x[0], () => "Updated");

        // then
        result.Should().BeFalse();
        obj[0].Should().Be("indexed"); // unchanged
    }
}
