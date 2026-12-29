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

    private sealed class HolderClass
    {
        public string? Name { get; set; }

        public TestClass Child { get; } = new();

        public int Count { get; set; }

        public string ThrowingProp
        {
            get => string.Empty;
            set => throw new InvalidOperationException("setter boom");
        }
    }

    private abstract class BaseEntityWithPrivateSetter
    {
        public string? TenantId { get; private set; }

        public string? CreatedBy { get; private init; }
    }

    private sealed class DerivedEntityWithPrivateSetter : BaseEntityWithPrivateSetter;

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

    [Fact]
    public void should_set_base_class_private_set_and_private_init_properties_on_derived_instance()
    {
        // given
        var entity = new DerivedEntityWithPrivateSetter();

        // when
        var setTenant = ObjectPropertiesHelper.TrySetPropertyValue(
            entity,
            nameof(BaseEntityWithPrivateSetter.TenantId),
            "tenant-1"
        );
        var setCreatedBy = ObjectPropertiesHelper.TrySetProperty(entity, x => x.CreatedBy, () => "alice");

        // then
        setTenant.Should().BeTrue();
        setCreatedBy.Should().BeTrue();
        entity.TenantId.Should().Be("tenant-1");
        entity.CreatedBy.Should().Be("alice");
    }

    [Fact]
    public void should_not_overwrite_root_property_when_selector_targets_nested_member()
    {
        // given
        var holder = new HolderClass { Name = "root" };

        // when
        var result = ObjectPropertiesHelper.TrySetProperty(holder, x => x.Child.Name, () => "nested");

        // then
        result.Should().BeFalse();
        holder.Name.Should().Be("root");
        holder.Child.Name.Should().BeNull();
    }

    [Fact]
    public void should_not_corrupt_lookup_when_caller_mutates_ignore_attributes_array()
    {
        // given
        var obj = new TestClass();
        Type[] ignoreAttrs = [typeof(ObsoleteAttribute)];

        // when - first call caches/checks with ObsoleteAttribute; caller then mutates the array in place
        var first = ObjectPropertiesHelper.TrySetPropertyValue(
            obj,
            nameof(TestClass.IgnoredProperty),
            "first",
            ignoreAttrs
        );
        ignoreAttrs[0] = typeof(IgnoreMeAttribute);
        var second = ObjectPropertiesHelper.TrySetPropertyValue(
            obj,
            nameof(TestClass.IgnoredProperty),
            "second",
            ignoreAttrs
        );
        var third = ObjectPropertiesHelper.TrySetPropertyValue(
            obj,
            nameof(TestClass.IgnoredProperty),
            "third",
            typeof(ObsoleteAttribute)
        );

        // then
        first.Should().BeTrue();
        second.Should().BeFalse();
        third.Should().BeTrue();
        obj.IgnoredProperty.Should().Be("third");
    }

    [Fact]
    public void should_reject_unboxed_value_type_instead_of_silently_discarding_write()
    {
        // given
        var unboxed = new TestStruct { Name = "original" };

        // when
        var act = () => ObjectPropertiesHelper.TrySetProperty(unboxed, x => x.Name, () => "updated");

        // then
        act.Should().Throw<ArgumentException>();
        unboxed.Name.Should().Be("original");
    }

    [Fact]
    public void should_throw_argument_exception_for_incompatible_value_type_and_target_invocation_for_setter_fault()
    {
        // given
        var holder = new HolderClass();

        // when
        var actWrongType = () => ObjectPropertiesHelper.TrySetPropertyValue(holder, nameof(HolderClass.Count), "bad");
        var actNullForInt = () =>
            ObjectPropertiesHelper.TrySetPropertyValue<HolderClass, object?>(holder, nameof(HolderClass.Count), null);
        var actSetterFault = () =>
            ObjectPropertiesHelper.TrySetPropertyValue(holder, nameof(HolderClass.ThrowingProp), "boom");

        // then
        actWrongType.Should().Throw<ArgumentException>();
        actNullForInt.Should().Throw<ArgumentException>();
        actSetterFault
            .Should()
            .Throw<System.Reflection.TargetInvocationException>()
            .WithInnerException<InvalidOperationException>();
    }
}
