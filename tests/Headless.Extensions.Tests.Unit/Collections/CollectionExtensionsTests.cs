// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Tests.Collections;

public sealed class CollectionExtensionsTests
{
    [Fact]
    public void add_if_not_contains_with_predicate()
    {
        List<int> collection = [4, 5, 6];

        collection.AddIfNotContains(x => x == 5, () => 5).Should().BeFalse();
        collection.Should().HaveCount(3);

        collection.AddIfNotContains(x => x == 42, () => 42).Should().BeTrue();
        collection.Should().HaveCount(4);

        collection.AddIfNotContains(x => x < 8, () => 8);
        collection.Should().HaveCount(4);

        collection.AddIfNotContains(x => x > 999, () => 8);
        collection.Should().HaveCount(5);
    }

    [Fact]
    public void add_range_list_adds_items()
    {
        // given
        var list = new List<int> { 1, 2 };
        var values = new[] { 3, 4, 5 };

        // when
        list.AddRange(values);

        // then
        list.Should().HaveCount(5).And.Contain([3, 4, 5]);
    }

    [Fact]
    public void add_range_set_adds_items()
    {
        // given
        var set = new HashSet<int> { 1, 2 };
        var values = new[] { 2, 3, 4 };

        // when
        set.AddRange(values);

        // then
        set.Should().HaveCount(4).And.Contain([1, 2, 3, 4]);
    }

    [Fact]
    public void add_range_generic_collection_adds_items()
    {
        // given
        ICollection<int> collection = [1, 2];
        var values = new[] { 3, 4 };

        // when
        collection.AddRange(values);

        // then
        collection.Should().HaveCount(4).And.Contain([1, 2, 3, 4]);
    }

    [Fact]
    public void is_null_or_empty_null_collection_returns_true()
    {
        // given
        List<int>? collection = null;

        // when & then
        collection.IsNullOrEmpty().Should().BeTrue();
    }

    [Fact]
    public void is_null_or_empty_empty_collection_returns_true()
    {
        // given
        var collection = new List<int>();

        // then & when
        collection.IsNullOrEmpty().Should().BeTrue();
    }

    [Fact]
    public void is_null_or_empty_non_empty_collection_returns_false()
    {
        // give
        var collection = new List<int> { 1, 2, 2 };

        // when & then
        collection.IsNullOrEmpty().Should().BeFalse();
    }

    [Fact]
    public void add_if_not_contains_adds_unique_item()
    {
        // given
        var list = new List<int> { 1, 2, 3 };

        // when
        var added = list.AddIfNotContains(4);

        // then
        added.Should().BeTrue();
        list.Should().Contain(4);
    }

    [Fact]
    public void add_if_not_contains_does_not_add_duplicate_item()
    {
        // given
        var list = new List<int> { 1, 2, 3 };

        // when
        var added = list.AddIfNotContains(2);

        // then
        added.Should().BeFalse();
        list.Should().HaveCount(3);
    }

    [Fact]
    public void add_if_not_contains_with_items_adds_unique_items()
    {
        // given
        var list = new List<int> { 1, 2, 3 };
        var items = new[] { 2, 3, 4 };
        // when
        var addedItems = list.AddIfNotContains(items);
        // then
        addedItems.Should().BeEquivalentTo([4]);
        list.Should().HaveCount(4).And.Contain(4);
    }

    [Fact]
    public void add_if_not_contains_with_items_uses_set_membership()
    {
        // given
        var set = new HashSet<int> { 1, 2, 3 };
        var items = new[] { 2, 3, 4, 4, 5 };
        // when
        var addedItems = set.AddIfNotContains(items);
        // then
        addedItems.Should().Equal(4, 5);
        set.Should().BeEquivalentTo([1, 2, 3, 4, 5]);
    }

    [Fact]
    public void remove_all_with_predicate_removes_matching_items()
    {
        // given
        ICollection<int> list = [1, 2, 3, 4];
        // when
        list.RemoveAll(x => x % 2 == 0);
        // then
        list.Should().BeEquivalentTo([1, 3]);
    }

    [Fact]
    public void remove_all_with_predicate_returns_removed_items_for_list_path()
    {
        // given - List<T> runtime source takes the List<T>.RemoveAll fast path; the returned list must still hold removed
        // items. Declared as ICollection<int> so the extension is invoked rather than List<T>.RemoveAll(Predicate<T>),
        // which the instance method would otherwise shadow (returning an int count).
        ICollection<int> list = [1, 2, 3, 4, 5, 6];
        // when
        var removed = list.RemoveAll(x => x % 2 == 0);
        // then
        removed.Should().Equal(2, 4, 6);
        list.Should().Equal(1, 3, 5);
    }

    [Fact]
    public void add_if_not_contains_with_items_dedupes_against_large_list_and_within_items()
    {
        // given - exceed the HashSet fast-path threshold so the snapshot branch is exercised
        var list = Enumerable.Range(1, 20).ToList();
        // when - 5 and 6 already exist; 21 is new but duplicated in the input
        var added = list.AddIfNotContains([5, 6, 21, 21]);
        // then
        added.Should().Equal(21);
        list.Should().HaveCount(21);
        list.Count(x => x == 21).Should().Be(1);
    }

    [Fact]
    public void remove_all_removes_specified_items()
    {
        // given
        var list = new List<int> { 1, 2, 3, 4 };
        var itemsToRemove = new[] { 2, 3 };
        // when
        list.RemoveAll(itemsToRemove);
        // then
        list.Should().BeEquivalentTo([1, 4]);
    }

    [Fact]
    public void should_evaluate_predicate_once_and_agree_across_list_and_collection_when_remove_all()
    {
        // given
        ICollection<int> list = [1, 2, 3, 4, 5];
        ICollection<int> collection = new Collection<int> { 1, 2, 3, 4, 5 };
        var listRemaining = 2;
        var collectionRemaining = 2;

        // when
        var listRemoved = list.RemoveAll(x => x % 2 == 0 && listRemaining-- > 0);
        var collectionRemoved = collection.RemoveAll(x => x % 2 == 0 && collectionRemaining-- > 0);

        // then
        listRemoved.Should().Equal(2, 4);
        list.Should().Equal(1, 3, 5);
        collectionRemoved.Should().Equal(2, 4);
        collection.Should().Equal(1, 3, 5);
    }

    [Fact]
    public void should_leave_list_unchanged_when_remove_all_predicate_throws()
    {
        // given
        ICollection<int> list = [1, 2, 3, 4];
        ICollection<int> collection = new Collection<int> { 1, 2, 3, 4 };

        // when
        var listAct = () => list.RemoveAll(x => x == 3 ? throw new InvalidOperationException("boom") : x == 1);
        var collectionAct = () =>
            collection.RemoveAll(x => x == 3 ? throw new InvalidOperationException("boom") : x == 1);

        // then
        listAct.Should().Throw<InvalidOperationException>();
        list.Should().Equal(1, 2, 3, 4);
        collectionAct.Should().Throw<InvalidOperationException>();
        collection.Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public void should_remove_matched_element_when_equal_elements_exist_in_non_list_ilist()
    {
        // given
        var first = new TaggedItem(1, "keep");
        var second = new TaggedItem(1, "remove");
        ICollection<TaggedItem> collection = new Collection<TaggedItem> { first, second };

        // when
        var removed = collection.RemoveAll(x => string.Equals(x.Tag, "remove", StringComparison.Ordinal));

        // then
        removed.Should().ContainSingle().Which.Should().BeSameAs(second);
        collection.Should().ContainSingle().Which.Should().BeSameAs(first);
    }

    [Fact]
    public void should_remove_items_when_remove_all_items_references_source()
    {
        // given
        ICollection<int> filteredSource = [1, 2, 3, 4];
        ICollection<int> selfSource = [1, 2, 3, 4];

        // when
        filteredSource.RemoveAll(filteredSource.Where(x => x % 2 == 0));
        selfSource.RemoveAll(selfSource);

        // then
        filteredSource.Should().Equal(1, 3);
        selfSource.Should().BeEmpty();
    }

    [Fact]
    public void should_throw_argument_null_when_remove_all_arguments_are_null()
    {
        // given
        ICollection<int>? nullSource = null;
        ICollection<int> source = [1, 2];

        // when & then
        FluentActions.Invoking(() => nullSource!.RemoveAll(_ => true)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => source.RemoveAll((Func<int, bool>)null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => nullSource!.RemoveAll([1])).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => source.RemoveAll((IEnumerable<int>)null!)).Should().Throw<ArgumentNullException>();
    }

    private sealed class TaggedItem(int id, string tag) : IEquatable<TaggedItem>
    {
        public int Id { get; } = id;

        public string Tag { get; } = tag;

        public bool Equals(TaggedItem? other) => other is not null && Id == other.Id;

        public override bool Equals(object? obj) => obj is TaggedItem other && Equals(other);

        public override int GetHashCode() => Id;
    }
}
