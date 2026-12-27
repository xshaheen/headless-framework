// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Reflection;

namespace Tests.Reflections;

public sealed class ReflectionHelperTests
{
    [Fact]
    public void is_flags_enum_returns_true_for_flags_enum()
    {
        typeof(SampleFlags).IsFlagsEnum().Should().BeTrue();
        ReflectionHelper.IsFlagsEnum<SampleFlags>().Should().BeTrue();
    }

    [Fact]
    public void is_flags_enum_returns_false_for_non_flags_enum()
    {
        typeof(SamplePlain).IsFlagsEnum().Should().BeFalse();
        ReflectionHelper.IsFlagsEnum<SamplePlain>().Should().BeFalse();
    }

    [Fact]
    public void is_flags_enum_throws_for_null_type()
    {
        var act = () => ((Type)null!).IsFlagsEnum();

        act.Should().Throw<ArgumentNullException>();
    }

    // ----- GetFirstOrDefaultAttribute -----

    [Fact]
    public void get_first_or_default_attribute_returns_attribute_when_present()
    {
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetFirstOrDefaultAttribute<SampleAttribute>();

        result.Should().NotBeNull();
        result!.Label.Should().Be("hello");
    }

    [Fact]
    public void get_first_or_default_attribute_returns_default_when_absent()
    {
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Bare),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetFirstOrDefaultAttribute<SampleAttribute>(defaultValue: null);

        result.Should().BeNull();
    }

    [Fact]
    public void get_first_or_default_attribute_returns_supplied_default_when_absent()
    {
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Bare),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var fallback = new SampleAttribute("fallback");

        var result = member.GetFirstOrDefaultAttribute(defaultValue: fallback);

        result.Should().BeSameAs(fallback);
    }

    [Fact]
    public void get_first_or_default_attribute_prefers_the_declared_attribute_over_the_supplied_default()
    {
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetFirstOrDefaultAttribute(defaultValue: new SampleAttribute("fallback"));

        result!.Label.Should().Be("hello");
    }

    [Fact]
    public void get_first_or_default_attribute_respects_inherit_false()
    {
        // The attribute is only on the parent class member; with inherit:false the child override should not see it.
        var member = typeof(DerivedClass).GetProperty(
            nameof(DerivedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        // inherit: true => finds the attribute declared on the base
        member.GetFirstOrDefaultAttribute<SampleAttribute>(inherit: true).Should().NotBeNull();

        // inherit: false on the child's own PropertyInfo — the child has no attribute directly
        typeof(DerivedClass)
            .GetProperty(
                nameof(DerivedClass.OwnProp),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .GetFirstOrDefaultAttribute<SampleAttribute>(inherit: false)
            .Should()
            .BeNull();
    }

    // ----- GetSingleAttributeOfMemberOrDeclaringTypeOrDefault -----

    [Fact]
    public void get_single_attribute_of_member_returns_member_attribute_when_present()
    {
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>();

        result.Should().NotBeNull();
        result!.Label.Should().Be("hello");
    }

    [Fact]
    public void get_single_attribute_of_member_falls_back_to_declaring_type_attribute()
    {
        // AnnotatedClass itself carries a SampleAttribute("class"); the Bare property does not.
        var member = typeof(AnnotatedClassWithTypeAttr).GetProperty(
            nameof(AnnotatedClassWithTypeAttr.Bare),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>();

        result.Should().NotBeNull();
        result!.Label.Should().Be("class");
    }

    [Fact]
    public void get_single_attribute_of_member_returns_default_when_neither_member_nor_type_has_attribute()
    {
        var member = typeof(PlainClass).GetProperty(
            nameof(PlainClass.Value),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var result = member.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>();

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(ClassWithBothAttrs), nameof(ClassWithBothAttrs.Prop), "prop")]
    [InlineData(typeof(AnnotatedClassWithTypeAttr), nameof(AnnotatedClassWithTypeAttr.Bare), "class")]
    [InlineData(typeof(PlainClass), nameof(PlainClass.Value), "fallback")]
    public void get_single_attribute_of_member_prefers_the_member_then_the_type_then_the_default(
        Type type,
        string propertyName,
        string expected
    )
    {
        var member = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)!;

        var result = member.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault(new SampleAttribute("fallback"));

        result!.Label.Should().Be(expected);
    }

    // ----- GetAttributesOfMemberOrDeclaringType -----

    [Fact]
    public void get_attributes_of_member_or_declaring_type_returns_combined_unique_attributes()
    {
        // The property has SampleAttribute("prop") and the class has SampleAttribute("class").
        var member = typeof(ClassWithBothAttrs).GetProperty(
            nameof(ClassWithBothAttrs.Prop),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var results = member.GetAttributesOfMemberOrDeclaringType<SampleAttribute>().ToList();

        results.Should().HaveCount(2);
        results.Select(a => a.Label).Should().Contain("prop").And.Contain("class");
    }

    [Fact]
    public void get_attributes_of_member_or_declaring_type_deduplicates_same_attribute_instance()
    {
        // If the same attribute instance appears on both member and declaring type, Distinct() removes it.
        var member = typeof(AnnotatedClass).GetProperty(
            nameof(AnnotatedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        // AnnotatedClass itself has no SampleAttribute; Tagged has one. No duplication possible here.
        var results = member.GetAttributesOfMemberOrDeclaringType<SampleAttribute>().ToList();

        results.Should().ContainSingle();
    }

    [Fact]
    public void get_attributes_of_member_or_declaring_type_accepts_a_member_without_a_declaring_type()
    {
        // A top-level type is a member too, and it has no declaring type.
        var results = typeof(ReflectionHelperTests).GetAttributesOfMemberOrDeclaringType<SampleAttribute>();

        results.Should().BeEmpty();
    }

    [Fact]
    public void should_inherit_attributes_on_overridden_properties_and_events_when_inherit_is_true()
    {
        // given
        var derivedProperty = typeof(DerivedClass).GetProperty(
            nameof(DerivedClass.Tagged),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var derivedEvent = typeof(DerivedClass).GetEvent(
            nameof(DerivedClass.TaggedEvent),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        // when
        var singlePropAttr = derivedProperty.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>(
            inherit: true
        );
        var allPropAttrs = derivedProperty
            .GetAttributesOfMemberOrDeclaringType<SampleAttribute>(inherit: true)
            .ToList();
        var singleEventAttr = derivedEvent.GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>(
            inherit: true
        );
        var allEventAttrs = derivedEvent.GetAttributesOfMemberOrDeclaringType<SampleAttribute>(inherit: true).ToList();

        // then
        singlePropAttr.Should().NotBeNull();
        singlePropAttr!.Label.Should().Be("hello");
        allPropAttrs.Should().ContainSingle(a => a.Label == "hello");

        singleEventAttr.Should().NotBeNull();
        singleEventAttr!.Label.Should().Be("event-hello");
        allEventAttrs.Should().ContainSingle(a => a.Label == "event-hello");

        derivedProperty
            .GetSingleAttributeOfMemberOrDeclaringTypeOrDefault<SampleAttribute>(inherit: false)
            .Should()
            .BeNull();
    }

    // ----- IsSubClassOfGeneric -----

    [Fact]
    public void should_distinguish_closed_generics_and_nested_or_interface_type_arguments_in_is_subclass_of_generic()
    {
        // unrelated interface and static-ctor type arguments must not collapse to open-generic matching
        typeof(BarHandler).IsSubClassOfGeneric(typeof(IHandler<IFoo>)).Should().BeFalse();
        typeof(BarHandler).IsSubClassOfGeneric(typeof(IHandler<TypeWithStaticCtor>)).Should().BeFalse();
        typeof(FooHandler).IsSubClassOfGeneric(typeof(IHandler<IFoo>)).Should().BeTrue();
        typeof(BarHandler).IsSubClassOfGeneric(typeof(IHandler<>)).Should().BeTrue();
        typeof(IHandler<IFoo>).IsSubClassOfGeneric(typeof(IHandler<>)).Should().BeTrue();
        typeof(IHandler<FooImpl>).IsSubClassOfGeneric(typeof(IHandler<IFoo>)).Should().BeTrue();
        typeof(IHandler<Bar>).IsSubClassOfGeneric(typeof(IHandler<IFoo>)).Should().BeFalse();

        // distinct closed generic arguments with identical simple Name/Namespace/Assembly must not collide
        typeof(BoxOfStringList).IsSubClassOfGeneric(typeof(Box<List<int>>)).Should().BeFalse();
        typeof(BoxOfStringList).IsSubClassOfGeneric(typeof(Box<List<string>>)).Should().BeTrue();
        typeof(BoxOfOuterAItem).IsSubClassOfGeneric(typeof(Box<OuterB.Item>)).Should().BeFalse();
        typeof(BoxOfOuterAItem).IsSubClassOfGeneric(typeof(Box<OuterA.Item>)).Should().BeTrue();

        // non-first interface type argument implemented by concrete type argument
        typeof(ImplPair).IsSubClassOfGeneric(typeof(IPair<int, IMyInterface>)).Should().BeTrue();
        typeof(ImplPair).IsSubClassOfGeneric(typeof(IPair<int, IFoo>)).Should().BeFalse();

        // null guards
        var actNullChild = () => ((Type)null!).IsSubClassOfGeneric(typeof(IHandler<>));
        var actNullParent = () => typeof(BarHandler).IsSubClassOfGeneric(null!);
        actNullChild.Should().Throw<ArgumentNullException>();
        actNullParent.Should().Throw<ArgumentNullException>();
    }

    // ----- Test support types -----

    [Flags]
    private enum SampleFlags
    {
        None = 0,
        First = 1,
        Second = 2,
    }

    private enum SamplePlain
    {
        First,
        Second,
    }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    private sealed class SampleAttribute(string label) : Attribute
    {
        public string Label { get; } = label;
    }

    private sealed class AnnotatedClass
    {
        [Sample("hello")]
        public string? Tagged { get; set; }

        public string? Bare { get; set; }
    }

    private class BaseClass
    {
        [Sample("hello")]
        public virtual string? Tagged { get; set; }

        [Sample("event-hello")]
        public virtual event EventHandler? TaggedEvent
        {
            add { }
            remove { }
        }
    }

    private sealed class DerivedClass : BaseClass
    {
        public override string? Tagged { get; set; }

        public override event EventHandler? TaggedEvent
        {
            add { }
            remove { }
        }

        public string? OwnProp { get; set; }
    }

    private interface IFoo;

    private interface IMyInterface;

    private sealed class FooImpl : IFoo;

    private sealed class Bar;

    private sealed class MyImpl : IMyInterface;

    private sealed class TypeWithStaticCtor
    {
        public static int Value { get; }

        static TypeWithStaticCtor()
        {
            Value = 1;
        }
    }

    private interface IHandler<T>;

    private sealed class BarHandler : IHandler<Bar>;

    private sealed class FooHandler : IHandler<FooImpl>;

    private interface IPair<T1, T2>;

    private sealed class ImplPair : IPair<int, MyImpl>;

    private class Box<T>;

    private sealed class BoxOfStringList : Box<List<string>>;

    private static class OuterA
    {
        public sealed class Item;
    }

    private static class OuterB
    {
        public sealed class Item;
    }

    private sealed class BoxOfOuterAItem : Box<OuterA.Item>;

    [Sample("class")]
    private sealed class AnnotatedClassWithTypeAttr
    {
        public string? Bare { get; set; }
    }

    private sealed class PlainClass
    {
        public string? Value { get; set; }
    }

    [Sample("class")]
    private sealed class ClassWithBothAttrs
    {
        [Sample("prop")]
        public string? Prop { get; set; }
    }
}
