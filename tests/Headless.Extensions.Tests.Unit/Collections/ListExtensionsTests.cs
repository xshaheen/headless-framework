// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Tests.Collections;

public sealed class ListExtensionsTests
{
    [Fact]
    public void insert_range_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();
        list.InsertRange(1, [7, 8, 9]);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 7);
        list.Should().HaveElementAt(2, 8);
        list.Should().HaveElementAt(3, 9);
        list.Should().HaveElementAt(4, 2);
        list.Should().HaveElementAt(5, 3);
    }

    [Fact]
    public void insert_after_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.InsertAfter(2, 42);

        list.Should().HaveCount(4);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 2);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 3);

        list.InsertAfter(3, 43);

        list.Should().HaveCount(5);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 2);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 3);
        list.Should().HaveElementAt(4, 43);
    }

    [Fact]
    public void insert_after_with_predicate_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.InsertAfter(i => i == 2, 42);

        list.Should().HaveCount(4);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 2);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 3);

        list.InsertAfter(i => i == 3, 43);

        list.Should().HaveCount(5);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 2);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 3);
        list.Should().HaveElementAt(4, 43);
    }

    [Fact]
    public void should_insert_to_first_if_not_found_when_insert_after_with_predicate()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.InsertAfter(i => i == 999, 42);

        list.Should().HaveCount(4);
        list.Should().HaveElementAt(0, 42);
        list.Should().HaveElementAt(1, 1);
        list.Should().HaveElementAt(2, 2);
        list.Should().HaveElementAt(3, 3);
    }

    [Fact]
    public void should_insert_after_the_first_element_when_insert_after_matches_it()
    {
        List<int> byItem = [1, 2, 3];
        List<int> byPredicate = [1, 2, 3];

        byItem.InsertAfter(1, 42);
        byPredicate.InsertAfter(i => i == 1, 42);

        byItem.Should().Equal(1, 42, 2, 3);
        byPredicate.Should().Equal(1, 42, 2, 3);
    }

    [Fact]
    public void insert_before_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.InsertBefore(2, 42);

        list.Should().HaveCount(4);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 42);
        list.Should().HaveElementAt(2, 2);
        list.Should().HaveElementAt(3, 3);

        list.InsertBefore(1, 43);

        list.Should().HaveCount(5);
        list.Should().HaveElementAt(0, 43);
        list.Should().HaveElementAt(1, 1);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 2);
        list.Should().HaveElementAt(4, 3);
    }

    [Fact]
    public void insert_before_with_predicate_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.InsertBefore(i => i == 2, 42);

        list.Should().HaveCount(4);
        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 42);
        list.Should().HaveElementAt(2, 2);
        list.Should().HaveElementAt(3, 3);

        list.InsertBefore(i => i == 1, 43);

        list.Should().HaveCount(5);
        list.Should().HaveElementAt(0, 43);
        list.Should().HaveElementAt(1, 1);
        list.Should().HaveElementAt(2, 42);
        list.Should().HaveElementAt(3, 2);
        list.Should().HaveElementAt(4, 3);
    }

    [Fact]
    public void replace_while_with_value_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.ReplaceWhile(i => i >= 2, 42);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 42);
        list.Should().HaveElementAt(2, 42);
    }

    [Fact]
    public void replace_while_with_factory_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.ReplaceWhile(i => i >= 2, i => i + 1);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 3);
        list.Should().HaveElementAt(2, 4);
    }

    [Fact]
    public void replace_first_with_value_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.ReplaceFirst(i => i >= 2, 42);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 42);
        list.Should().HaveElementAt(2, 3);
    }

    [Fact]
    public void replace_first_with_factory_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.ReplaceFirst(i => i >= 2, i => i + 1);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 3);
        list.Should().HaveElementAt(2, 3);
    }

    [Fact]
    public void replace_first_with_item_tests()
    {
        var list = Enumerable.Range(1, 3).ToList();

        list.ReplaceFirst(2, 42);

        list.Should().HaveElementAt(0, 1);
        list.Should().HaveElementAt(1, 42);
        list.Should().HaveElementAt(2, 3);
    }

    [Fact]
    public void should_replace_only_the_first_match_when_replace_first_with_item()
    {
        List<int> list = [1, 2, 2];

        list.ReplaceFirst(2, 42);

        list.Should().Equal(1, 42, 2);
    }

    [Fact]
    public void should_leave_the_list_unchanged_when_replace_first_finds_no_match()
    {
        List<int> list = [1, 2, 3];

        list.ReplaceFirst(i => i > 9, 42);
        list.ReplaceFirst(i => i > 9, i => i + 1);
        list.ReplaceFirst(9, 42);

        list.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void should_replace_non_comparable_reference_type_when_replace_first_with_item()
    {
        // given - records are not IComparable; the old Comparer<T>.Default.Compare path threw for them.
        var a = new Box(1);
        var c = new Box(3);
        var list = new List<Box> { a, new(2), c };

        // when
        list.ReplaceFirst(new Box(2), new Box(42));

        // then
        list.Should().Equal(a, new Box(42), c);
    }

    [Fact]
    public void should_add_when_get_or_add_no_value_type_element_matches()
    {
        // given - regression: the old FirstOrDefault + "is not null" check treated a value-type default
        // as a hit, so a non-matching selector returned default(int) and never appended a new element.
        var list = new List<int> { 1, 2, 3 };

        // when
        var result = list.GetOrAdd(x => x == 99, () => 42);

        // then
        result.Should().Be(42);
        list.Should().Equal(1, 2, 3, 42);
    }

    [Fact]
    public void should_return_existing_value_type_match_without_adding_when_get_or_add()
    {
        // given
        var list = new List<int> { 1, 2, 3 };

        // when
        var result = list.GetOrAdd(x => x == 2, () => 42);

        // then
        result.Should().Be(2);
        list.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void should_move_matching_element_to_target_index_when_move_item()
    {
        // given
        var list = new List<int> { 1, 2, 3, 4 };

        // when
        list.MoveItem(x => x == 4, 0);

        // then
        list.Should().Equal(4, 1, 2, 3);
    }

    [Fact]
    public void should_throw_when_move_item_no_element_matches()
    {
        // given
        var list = new List<int> { 1, 2, 3 };

        // when
        var act = () => list.MoveItem(x => x == 99, 0);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(4)]
    public void should_leave_the_list_intact_when_move_item_target_is_out_of_range(int targetIndex)
    {
        // given
        var list = new List<int> { 1, 2, 3 };

        // when
        var act = () => list.MoveItem(x => x == 1, targetIndex);

        // then - a late failure would throw after the element had already been removed
        act.Should().Throw<ArgumentOutOfRangeException>();
        list.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(-1, 3)]
    [InlineData(0, -1)]
    [InlineData(-1, 0)]
    [InlineData(99, 0)]
    [InlineData(1, 3)]
    public void should_throw_and_leave_list_unchanged_when_remove_range_is_out_of_range(int index, int count)
    {
        // given
        IList<int> list = [10, 20, 30];
        IList<int> collection = new Collection<int> { 10, 20, 30 };

        // when
        var listAct = () => list.RemoveRange(index, count);
        var collectionAct = () => collection.RemoveRange(index, count);

        // then
        listAct.Should().Throw<ArgumentOutOfRangeException>();
        list.Should().Equal(10, 20, 30);
        collectionAct.Should().Throw<ArgumentOutOfRangeException>();
        collection.Should().Equal(10, 20, 30);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public void should_throw_and_leave_list_unchanged_when_insert_range_index_is_out_of_range(int index)
    {
        // given
        IList<int> list = [10, 20, 30];
        IList<int> collection = new Collection<int> { 10, 20, 30 };

        // when
        var listAct = () => list.InsertRange(index, []);
        var collectionAct = () => collection.InsertRange(index, []);

        // then
        listAct.Should().Throw<ArgumentOutOfRangeException>();
        list.Should().Equal(10, 20, 30);
        collectionAct.Should().Throw<ArgumentOutOfRangeException>();
        collection.Should().Equal(10, 20, 30);
    }

    [Fact]
    public void should_insert_snapshot_when_insert_range_inserts_list_into_itself()
    {
        // given
        IList<int> list = [1, 2, 3];
        IList<int> collection = new Collection<int> { 1, 2, 3 };

        // when
        list.InsertRange(1, list);
        collection.InsertRange(1, collection);

        // then
        list.Should().Equal(1, 1, 2, 3, 2, 3);
        collection.Should().Equal(1, 1, 2, 3, 2, 3);
    }

    [Fact]
    public void should_throw_argument_null_when_insert_range_or_remove_range_arguments_are_null()
    {
        // given
        IList<int>? nullList = null;
        IList<int> collection = new Collection<int> { 1, 2 };

        // when & then
        FluentActions.Invoking(() => nullList!.InsertRange(0, [])).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => collection.InsertRange(0, null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => nullList!.RemoveRange(0, 0)).Should().Throw<ArgumentNullException>();
    }

    private sealed record Box(int Value);
}
