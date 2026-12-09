// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class CollectionEnvelopeTests : TestBase
{
    private static readonly JsonSerializerOptions _WebOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void should_wrap_items_and_coerce_null_to_empty()
    {
        // given
        var items = new[] { 1, 2, 3 };

        // when
        var populated = new CollectionEnvelope<int>(items);
        var fromNull = new CollectionEnvelope<int>(null!);
        var mutatedToNull = populated with { Items = null! };

        // then
        populated.Items.Should().BeSameAs(items);
        fromNull.Items.Should().NotBeNull().And.BeEmpty();
        mutatedToNull.Items.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void should_support_record_equality_and_deconstruction()
    {
        // given
        var items = new[] { "a", "b" };
        var first = new CollectionEnvelope<string>(items);
        var second = new CollectionEnvelope<string>(items);

        // when
        first.Deconstruct(out var deconstructed);

        // then
        first.Should().Be(second);
        first.GetHashCode().Should().Be(second.GetHashCode());
        deconstructed.Should().BeSameAs(items);
    }

    [Fact]
    public void should_return_shared_empty_instance()
    {
        // when
        var first = CollectionEnvelope.Empty<string>();
        var second = CollectionEnvelope.Empty<string>();

        // then
        first.Should().BeSameAs(second);
        first.Items.Should().BeEmpty();
    }

    [Fact]
    public void should_wrap_collection_without_copying_via_from()
    {
        // given
        IReadOnlyCollection<int> source = [10, 20];

        // when
        var envelope = CollectionEnvelope.From(source);
        var fromNull = CollectionEnvelope.From<int>(null);

        // then
        envelope.Items.Should().BeSameAs(source);
        fromNull.Should().BeSameAs(CollectionEnvelope.Empty<int>());
    }

    [Fact]
    public void should_convert_array_list_and_hashset_implicitly_and_via_factories()
    {
        // given
        int[] array = [1, 2];
        List<int> list = [3, 4];
        HashSet<int> set = [5, 6];

        // when
        CollectionEnvelope<int> implicitArray = array;
        CollectionEnvelope<int> implicitList = list;
        CollectionEnvelope<int> implicitSet = set;
        CollectionEnvelope<int> nullArray = (int[]?)null;
        CollectionEnvelope<int> nullList = (List<int>?)null;
        CollectionEnvelope<int> nullSet = (HashSet<int>?)null;

        // then
        implicitArray.Items.Should().BeSameAs(array);
        implicitList.Items.Should().BeSameAs(list);
        implicitSet.Items.Should().BeSameAs(set);
        CollectionEnvelope.FromArray(array).Items.Should().BeSameAs(array);
        CollectionEnvelope.FromList(list).Items.Should().BeSameAs(list);
        CollectionEnvelope.FromHashSet(set).Items.Should().BeSameAs(set);
        nullArray.Should().BeSameAs(CollectionEnvelope.Empty<int>());
        nullList.Should().BeSameAs(CollectionEnvelope.Empty<int>());
        nullSet.Should().BeSameAs(CollectionEnvelope.Empty<int>());
        CollectionEnvelope.FromArray<int>(null).Should().BeSameAs(CollectionEnvelope.Empty<int>());
        CollectionEnvelope.FromList<int>(null).Should().BeSameAs(CollectionEnvelope.Empty<int>());
        CollectionEnvelope.FromHashSet<int>(null).Should().BeSameAs(CollectionEnvelope.Empty<int>());
    }

    [Fact]
    public void should_materialize_enumerable_once_and_coerce_null()
    {
        // given
        var enumerations = 0;

        IEnumerable<int> Sequence()
        {
            enumerations++;
            yield return 1;
            yield return 2;
        }

        // when
        var envelope = CollectionEnvelope.FromEnumerable(Sequence());
        var fromNull = CollectionEnvelope.FromEnumerable<int>(null);

        // then
        enumerations.Should().Be(1);
        envelope.Items.Should().Equal(1, 2);
        fromNull.Should().BeSameAs(CollectionEnvelope.Empty<int>());
    }

    [Fact]
    public void should_project_items_with_select()
    {
        // given
        var envelope = new CollectionEnvelope<int>([1, 2, 3]);
        var empty = CollectionEnvelope.Empty<int>();

        // when
        var mapped = envelope.Select(x => x.ToString(CultureInfo.InvariantCulture));
        var mappedEmpty = empty.Select(x => x.ToString(CultureInfo.InvariantCulture));
        var nullMap = () => envelope.Select<string>(null!);

        // then
        mapped.Items.Should().Equal("1", "2", "3");
        mappedEmpty.Should().BeSameAs(CollectionEnvelope.Empty<string>());
        nullMap.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_filter_items_with_where()
    {
        // given
        var envelope = new CollectionEnvelope<int>([1, 2, 3, 4, 5]);
        var empty = CollectionEnvelope.Empty<int>();

        // when
        var filtered = envelope.Where(x => x > 2);
        var noMatch = envelope.Where(x => x > 10);
        var filteredEmpty = empty.Where(x => x > 0);
        var nullPredicate = () => envelope.Where(null!);

        // then
        filtered.Items.Should().Equal(3, 4, 5);
        noMatch.Should().BeSameAs(CollectionEnvelope.Empty<int>());
        filteredEmpty.Should().BeSameAs(CollectionEnvelope.Empty<int>());
        nullPredicate.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_serialize_and_deserialize_as_items_object()
    {
        // given
        var envelope = CollectionEnvelope.From<string>(["alpha", "beta"]);

        // when
        var json = JsonSerializer.Serialize(envelope, _WebOptions);
        var roundTrip = JsonSerializer.Deserialize<CollectionEnvelope<string>>(json, _WebOptions);
        var fromNullItems = JsonSerializer.Deserialize<CollectionEnvelope<string>>("""{"items":null}""", _WebOptions);
        var fromEmptyObject = JsonSerializer.Deserialize<CollectionEnvelope<string>>("{}", _WebOptions);

        // then
        json.Should().Be("""{"items":["alpha","beta"]}""");
        roundTrip.Should().NotBeNull();
        roundTrip!.Items.Should().Equal("alpha", "beta");
        fromNullItems.Should().NotBeNull();
        fromNullItems!.Items.Should().NotBeNull().And.BeEmpty();
        fromEmptyObject.Should().NotBeNull();
        fromEmptyObject!.Items.Should().NotBeNull().And.BeEmpty();
    }
}
