// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Tests.Collections;

public sealed class DictionaryExtensionsTests
{
    [Fact]
    public void should_return_true_when_dictionary_equal_dictionaries_are_equal()
    {
        // given
        var first = new Dictionary<string, int>(StringComparer.Ordinal) { { "one", 1 }, { "two", 2 } };

        var second = new Dictionary<string, int>(StringComparer.Ordinal) { { "one", 1 }, { "two", 2 } };

        // when
        var result = first.DictionaryEqual(second);

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_false_when_dictionary_equal_dictionaries_have_different_values()
    {
        // given
        var first = new Dictionary<string, int>(StringComparer.Ordinal) { { "one", 1 }, { "two", 2 } };

        var second = new Dictionary<string, int>(StringComparer.Ordinal) { { "one", 1 }, { "two", 3 } };

        // when
        var result = first.DictionaryEqual(second);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_false_when_dictionary_equal_one_side_is_null()
    {
        // given
        Dictionary<string, int>? missing = null;
        var empty = new Dictionary<string, int>(StringComparer.Ordinal);

        // when & then
        empty.DictionaryEqual(missing!).Should().BeFalse();
        missing!.DictionaryEqual(empty).Should().BeFalse();
    }

    [Fact]
    public void should_use_the_value_comparer_when_dictionary_equal()
    {
        // given
        var first = new Dictionary<string, string>(StringComparer.Ordinal) { { "key", "value" } };
        var second = new Dictionary<string, string>(StringComparer.Ordinal) { { "key", "VALUE" } };

        // when & then
        first.DictionaryEqual(second).Should().BeFalse();
        first.DictionaryEqual(second, StringComparer.OrdinalIgnoreCase).Should().BeTrue();
    }

    [Fact]
    public void should_return_false_both_ways_when_dictionary_equal_coarser_comparer_hides_missing_key()
    {
        // given
        var first = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["A"] = 1 };
        var second = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["a"] = 1, ["b"] = 2 };

        // when & then
        first.DictionaryEqual(second).Should().BeFalse();
        second.DictionaryEqual(first).Should().BeFalse();
    }

    [Fact]
    public void should_return_true_both_ways_when_dictionary_equal_different_comparers_have_same_keys()
    {
        // given
        var first = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 };
        var second = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["a"] = 1, ["b"] = 2 };

        // when & then
        first.DictionaryEqual(second).Should().BeTrue();
        second.DictionaryEqual(first).Should().BeTrue();
    }

    [Fact]
    public void should_return_the_value_if_key_exists_when_get_or_default()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { { "key", 42 } };

        // when & then
        dictionary.GetOrDefault("key").Should().Be(42);
    }

    [Fact]
    public void should_return_default_value_if_key_does_not_exist_when_get_or_default()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal);

        // when
        var result = dictionary.GetOrDefault("key");

        // then
        result.Should().Be(0);
    }

    [Fact]
    public void should_return_existing_value_if_key_exists_when_get_or_add()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { { "key", 42 } };

        // when
        var result = dictionary.GetOrAdd("key", _ => 100);

        // then
        result.Should().Be(42);
    }

    [Fact]
    public void should_add_and_return_value_if_key_does_not_exist_when_get_or_add()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal);

        // when
        var result = dictionary.GetOrAdd("key", _ => 100);

        // then
        result.Should().Be(100);
        dictionary.Should().ContainKey("key").WhoseValue.Should().Be(100);
    }

    [Fact]
    public void should_leave_key_absent_and_reinvoke_factory_when_get_or_add_factory_throws()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal);
        var attempts = 0;

        // when
        var act = () => dictionary.GetOrAdd("key", _ =>
            {
                attempts++;
                throw new InvalidOperationException("boom");
            });

        // then
        act.Should().Throw<InvalidOperationException>();
        dictionary.Should().NotContainKey("key");

        var value = dictionary.GetOrAdd("key", _ =>
        {
            attempts++;
            return 42;
        });

        attempts.Should().Be(2);
        value.Should().Be(42);
        dictionary.Should().ContainKey("key").WhoseValue.Should().Be(42);
    }

    [Fact]
    public void should_preserve_result_when_get_or_add_factory_grows_dictionary()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal);

        // when
        var result = dictionary.GetOrAdd("target", _ =>
        {
            for (var i = 0; i < 100; i++)
            {
                dictionary[$"other-{i}"] = i;
            }

            return 999;
        });

        // then
        result.Should().Be(999);
        dictionary.Should().ContainKey("target").WhoseValue.Should().Be(999);
    }

    [Fact]
    public void should_preserve_updated_value_when_try_update_factory_grows_dictionary()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { ["target"] = 1 };

        // when
        var updated = dictionary.TryUpdate("target", _ =>
        {
            for (var i = 0; i < 100; i++)
            {
                dictionary[$"other-{i}"] = i;
            }

            return 999;
        });

        // then
        updated.Should().BeTrue();
        dictionary.Should().ContainKey("target").WhoseValue.Should().Be(999);
    }

    [Fact]
    public void should_return_false_and_keep_key_absent_when_try_update_factory_removes_key()
    {
        // given
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { ["target"] = 1 };

        // when
        var updated = dictionary.TryUpdate("target", key =>
        {
            dictionary.Remove(key);
            return 999;
        });

        // then
        updated.Should().BeFalse();
        dictionary.Should().NotContainKey("target");
    }

    [Fact]
    public void should_throw_argument_null_when_get_or_add_or_try_update_arguments_are_null()
    {
        // given
        Dictionary<string, int>? nullDictionary = null;
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { ["key"] = 1 };

        // when & then
        FluentActions.Invoking(() => nullDictionary!.GetOrAdd("key", _ => 1)).Should().Throw<ArgumentNullException>();
        FluentActions
            .Invoking(() => dictionary.GetOrAdd("key", (Func<string, int>)null!))
            .Should()
            .Throw<ArgumentNullException>();
        FluentActions.Invoking(() => nullDictionary!.TryUpdate("key", _ => 1)).Should().Throw<ArgumentNullException>();
        FluentActions
            .Invoking(() => dictionary.TryUpdate("key", (Func<string, int>)null!))
            .Should()
            .Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_copy_all_pairs_and_return_same_instance_when_add_dictionary()
    {
        // given
        var target = new Dictionary<string, int>(StringComparer.Ordinal) { { "a", 1 } };
        var other = new Dictionary<string, int>(StringComparer.Ordinal) { { "b", 2 }, { "c", 3 } };

        // when
        var result = target.AddDictionary(other);

        // then
        result.Should().BeSameAs(target);
        target.Should().HaveCount(3);
        target.Should().ContainKey("b").WhoseValue.Should().Be(2);
        target.Should().ContainKey("c").WhoseValue.Should().Be(3);
    }

    [Fact]
    public void should_copy_all_pairs_from_readonly_dictionary_when_add_dictionary()
    {
        // given - the added dictionary is the larger one
        var target = new Dictionary<string, int>(StringComparer.Ordinal) { { "a", 1 } };
        var other = new ReadOnlyDictionary<string, int>(
            new Dictionary<string, int>(StringComparer.Ordinal) { { "b", 2 }, { "c", 3 } }
        );

        // when
        var result = target.AddDictionary(other);

        // then
        result.Should().BeSameAs(target);
        target.Should().HaveCount(3);
        target.Should().ContainKey("b").WhoseValue.Should().Be(2);
        target.Should().ContainKey("c").WhoseValue.Should().Be(3);
    }
}
