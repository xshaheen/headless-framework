// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Tests.Core;

public sealed class RandomExtensionsTests
{
    private static readonly Dictionary<string, Func<Random, int[], int>> _Pickers = new(StringComparer.Ordinal)
    {
        ["Pick"] = static (random, items) => random.Pick(items),
        ["GetItem(array)"] = static (random, items) => random.GetItem(items),
        ["GetItem(List)"] = static (random, items) => random.GetItem(new List<int>(items)),
        ["GetItem(Collection)"] = static (random, items) => random.GetItem(new Collection<int>(items)),
        ["GetItem(ReadOnlyCollection)"] = static (random, items) => random.GetItem(new ReadOnlyCollection<int>(items)),
        ["GetItem(LinkedList)"] = static (random, items) => random.GetItem(new LinkedList<int>(items)),
        ["GetItem(SortedSet)"] = static (random, items) => random.GetItem(new SortedSet<int>(items)),
        ["GetItem(IList)"] = static (random, items) => random.GetItem((IList<int>)items),
        ["GetItem(ICollection)"] = static (random, items) => random.GetItem((ICollection<int>)items),
        ["GetItem(ReadOnlySpan)"] = static (random, items) => random.GetItem((ReadOnlySpan<int>)items),
        ["GetItem(ReadOnlyMemory)"] = static (random, items) => random.GetItem((ReadOnlyMemory<int>)items),
        ["GetItem(IReadOnlyList)"] = static (random, items) => random.GetItem((IReadOnlyList<int>)items),
        ["GetItem(IReadOnlyCollection)"] = static (random, items) => random.GetItem((IReadOnlyCollection<int>)items),
        ["GetItem(HashSet)"] = static (random, items) => random.GetItem(items.ToHashSet()),
    };

    public static TheoryData<string> PickerNames => [.. _Pickers.Keys];

    [Theory]
    [MemberData(nameof(PickerNames))]
    public void should_reach_every_item_and_nothing_else_when_picking(string picker)
    {
        // given
        var random = new Random(12345);
        int[] items = [10, 20, 30];

        // when
        var picked = Enumerable.Range(0, 200).Select(_ => _Pickers[picker](random, items)).Distinct();

        // then
        picked.Should().BeEquivalentTo(items);
    }

    [Theory]
    [MemberData(nameof(PickerNames))]
    public void should_throw_when_picking_from_an_empty_source(string picker)
    {
        // given
        var random = new Random(12345);

        // when
        var act = () => _Pickers[picker](random, []);

        // then
        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_throw_argument_null_when_random_is_null_for_random_helpers()
    {
        Random? random = null;

        FluentActions.Invoking(() => random!.GetRandomOf(1, 2)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => random!.GetRandomOfList([1, 2])).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => random!.GenerateRandomizedList([1, 2])).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_enumerate_single_pass_sequence_once_when_generating_randomized_list()
    {
        // given
        var random = new Random(12345);
        var enumerations = 0;

        IEnumerable<int> singlePass()
        {
            enumerations++;
            if (enumerations > 1)
            {
                yield break;
            }

            yield return 10;
            yield return 20;
            yield return 30;
        }

        // when
        var result = random.GenerateRandomizedList(singlePass());

        // then
        enumerations.Should().Be(1);
        result.Should().BeEquivalentTo([10, 20, 30]);
    }

    [Fact]
    public void should_throw_argument_exception_with_items_param_name_when_generating_randomized_list_from_empty_sequence()
    {
        // given
        var random = new Random(12345);

        // when
        var act = () => random.GenerateRandomizedList(Enumerable.Empty<int>());

        // then
        act.Should().ThrowExactly<ArgumentException>().Which.ParamName.Should().Be("items");
    }
}
