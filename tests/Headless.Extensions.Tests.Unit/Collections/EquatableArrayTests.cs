// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Collections;

namespace Tests.Collections;

public sealed class EquatableArrayTests
{
    // Equals tests

    [Fact]
    public void should_return_true_for_equal_arrays_when_equals()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_false_for_different_length_when_equals()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2]);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_false_for_different_elements_when_equals()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 4]);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_true_for_both_empty_when_equals()
    {
        // given
        var array1 = new EquatableArray<int>([]);
        var array2 = new EquatableArray<int>([]);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_true_for_equal_arrays_when_equals_object()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        object array2 = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_false_for_non_equatable_array_when_equals_object()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        object other = "not an array";

        // when
        var result = array1.Equals(other);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_use_custom_comparer_when_equals()
    {
        // given
        var array1 = new EquatableArray<string>(["a", "b"], StringComparer.OrdinalIgnoreCase);
        var array2 = new EquatableArray<string>(["A", "B"], StringComparer.OrdinalIgnoreCase);

        // when
        var result = array1.Equals(array2);

        // then
        result.Should().BeTrue();
    }

    // GetHashCode tests

    [Fact]
    public void should_be_consistent_for_equal_arrays_when_get_hash_code()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 3]);

        // when
        var hash1 = array1.GetHashCode();
        var hash2 = array2.GetHashCode();

        // then
        hash1.Should().Be(hash2);
    }

    [Fact]
    public void should_differ_for_different_arrays_when_get_hash_code()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 4]);

        // when
        var hash1 = array1.GetHashCode();
        var hash2 = array2.GetHashCode();

        // then
        hash1.Should().NotBe(hash2);
    }

    [Fact]
    public void should_return_zero_for_null_array_when_get_hash_code()
    {
        // given
        var array = new EquatableArray<int>(null!);

        // when
        var result = array.GetHashCode();

        // then
        result.Should().Be(0);
    }

    [Fact]
    public void should_use_custom_comparer_when_get_hash_code()
    {
        // given
        var array1 = new EquatableArray<string>(["a", "b"], StringComparer.OrdinalIgnoreCase);
        var array2 = new EquatableArray<string>(["A", "B"], StringComparer.OrdinalIgnoreCase);
        var different = new EquatableArray<string>(["a", "c"], StringComparer.OrdinalIgnoreCase);

        // when
        var hash1 = array1.GetHashCode();
        var hash2 = array2.GetHashCode();

        // then
        hash1.Should().Be(hash2);
        hash1.Should().NotBe(different.GetHashCode());
    }

    [Fact]
    public void should_treat_default_null_and_empty_arrays_as_equal_with_same_hash_code()
    {
        // given
        EquatableArray<string> defaultArray = default;
        var nullArray = new EquatableArray<string>(null!);
        var emptyArray = new EquatableArray<string>([]);
        var emptyWithComparer = new EquatableArray<string>([], StringComparer.OrdinalIgnoreCase);

        // when & then
        defaultArray.Equals(emptyArray).Should().BeTrue();
        emptyArray.Equals(defaultArray).Should().BeTrue();
        nullArray.Equals(emptyArray).Should().BeTrue();
        defaultArray.Equals(emptyWithComparer).Should().BeTrue();
        emptyWithComparer.Equals(defaultArray).Should().BeTrue();
        emptyArray.Equals(emptyWithComparer).Should().BeTrue();

        defaultArray.GetHashCode().Should().Be(0);
        nullArray.GetHashCode().Should().Be(0);
        emptyArray.GetHashCode().Should().Be(0);
        emptyWithComparer.GetHashCode().Should().Be(0);

        HashSet<EquatableArray<string>> set = [emptyArray];
        set.Should().Contain(defaultArray);
        set.Should().Contain(nullArray);
        set.Should().Contain(emptyWithComparer);

        HashSet<EquatableArray<string>> comparerSet = [emptyWithComparer];
        comparerSet.Should().Contain(defaultArray);
        comparerSet.Should().Contain(emptyArray);
    }

    [Fact]
    public void should_hash_null_elements_with_custom_comparer_when_get_hash_code()
    {
        // given
        var array1 = new EquatableArray<string>([null!, "a"], StringComparer.OrdinalIgnoreCase);
        var array2 = new EquatableArray<string>([null!, "A"], StringComparer.OrdinalIgnoreCase);

        // when
        var hash1 = array1.GetHashCode();
        var hash2 = array2.GetHashCode();

        // then
        array1.Equals(array2).Should().BeTrue();
        hash1.Should().Be(hash2);
    }

    [Fact]
    public void should_be_unequal_both_ways_when_non_empty_arrays_have_different_comparers()
    {
        // given
        var caseInsensitive = new EquatableArray<string>(["a"], StringComparer.OrdinalIgnoreCase);
        var defaultCase = new EquatableArray<string>(["A"]);
        var sameTextDefault = new EquatableArray<string>(["a"]);
        var intDefault = new EquatableArray<int>([1, 2]);
        var intExplicitDefault = new EquatableArray<int>([1, 2], EqualityComparer<int>.Default);

        // when & then
        caseInsensitive.Equals(defaultCase).Should().BeFalse();
        defaultCase.Equals(caseInsensitive).Should().BeFalse();
        caseInsensitive.Equals(sameTextDefault).Should().BeFalse();
        sameTextDefault.Equals(caseInsensitive).Should().BeFalse();
        intDefault.Equals(intExplicitDefault).Should().BeTrue();
        intExplicitDefault.Equals(intDefault).Should().BeTrue();
        intDefault.GetHashCode().Should().Be(intExplicitDefault.GetHashCode());
    }

    // Operator tests

    [Fact]
    public void should_return_true_for_equal_arrays_when_equality_operator()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array1 == array2;

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_false_for_different_arrays_when_equality_operator()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 4]);

        // when
        var result = array1 == array2;

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_false_for_equal_arrays_when_inequality_operator()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array1 != array2;

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_true_for_different_arrays_when_inequality_operator()
    {
        // given
        var array1 = new EquatableArray<int>([1, 2, 3]);
        var array2 = new EquatableArray<int>([1, 2, 4]);

        // when
        var result = array1 != array2;

        // then
        result.Should().BeTrue();
    }

    // AsSpan tests

    [Fact]
    public void should_return_span_of_underlying_array_when_as_span()
    {
        // given
        var array = new EquatableArray<int>([1, 2, 3]);

        // when
        var span = array.AsSpan();

        // then
        span.Length.Should().Be(3);
        span[0].Should().Be(1);
        span[1].Should().Be(2);
        span[2].Should().Be(3);
    }

    // AsArray tests

    [Fact]
    public void should_return_underlying_array_when_as_array()
    {
        // given
        int[] original = [1, 2, 3];
        var equatableArray = new EquatableArray<int>(original);

        // when
        var result = equatableArray.AsArray();

        // then
        result.Should().BeSameAs(original);
    }

    // Count tests

    [Fact]
    public void should_return_length_of_array_when_count()
    {
        // given
        var array = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array.Count;

        // then
        result.Should().Be(3);
    }

    [Fact]
    public void should_return_zero_for_null_array_when_count()
    {
        // given
        var array = new EquatableArray<int>(null!);

        // when
        var result = array.Count;

        // then
        result.Should().Be(0);
    }

    [Fact]
    public void should_return_zero_for_empty_array_when_count()
    {
        // given
        var array = new EquatableArray<int>([]);

        // when
        var result = array.Count;

        // then
        result.Should().Be(0);
    }

    // IEnumerable tests

    [Fact]
    public void should_iterate_over_elements_when_enumerable()
    {
        // given
        var array = new EquatableArray<int>([1, 2, 3]);

        // when
        var result = array.ToList();

        // then
        result.Should().BeEquivalentTo([1, 2, 3]);
    }

    [Fact]
    public void should_return_empty_for_null_array_when_enumerable()
    {
        // given
        var array = new EquatableArray<int>(null!);

        // when
        var result = array.ToList();

        // then
        result.Should().BeEmpty();
    }

    [Fact]
    public void should_iterate_over_elements_when_non_generic_enumerable()
    {
        // given
        var array = new EquatableArray<int>([1, 2, 3]);
        var enumerable = (System.Collections.IEnumerable)array;

        // when
        var result = new List<int>();
        foreach (var item in enumerable)
        {
            result.Add((int)item);
        }

        // then
        result.Should().BeEquivalentTo([1, 2, 3]);
    }

    [Fact]
    public void should_return_empty_for_default_array_when_non_generic_enumerable()
    {
        // given
        System.Collections.IEnumerable enumerable = default(EquatableArray<int>);

        // when: LINQ's Cast would hand back the generic enumerable, so the non-generic one is asked directly
        var enumerator = enumerable.GetEnumerator();

        // then
        enumerator.MoveNext().Should().BeFalse();
    }

    [Fact]
    public void should_return_empty_for_default_array_when_generic_enumerable()
    {
        // given
        IEnumerable<int> enumerable = default(EquatableArray<int>);

        // when
        using var enumerator = enumerable.GetEnumerator();

        // then
        enumerator.MoveNext().Should().BeFalse();
    }
}
