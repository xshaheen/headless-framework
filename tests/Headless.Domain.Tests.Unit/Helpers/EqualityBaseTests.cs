// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Domain;

namespace Tests.Helpers;

public sealed class EqualityBaseTests
{
    private sealed class IdEqualityItem : EqualityBase<IdEqualityItem>
    {
        public Guid Id { get; init; }

        public string? Description { get; init; }

        protected override bool EqualityComponentsEqual(IdEqualityItem other)
        {
            return Id.Equals(other.Id);
        }

        protected override void BuildHashCode(ref HashCode hash)
        {
            hash.Add(Id);
        }
    }

    private sealed class CompositeEqualityItem : EqualityBase<CompositeEqualityItem>
    {
        public string? Name { get; init; }

        public int Value { get; init; }

        protected override bool EqualityComponentsEqual(CompositeEqualityItem other)
        {
            return string.Equals(Name, other.Name, StringComparison.Ordinal) && Value == other.Value;
        }

        protected override void BuildHashCode(ref HashCode hash)
        {
            hash.Add(Name, StringComparer.Ordinal);
            hash.Add(Value);
        }
    }

    [Fact]
    public void should_compare_based_on_yielded_items_only()
    {
        var id = Guid.NewGuid();
        var item1 = new IdEqualityItem { Id = id, Description = "Item 1" };
        var item2 = new IdEqualityItem { Id = id, Description = "Item 2" };

        item1.Equals(item2).Should().BeTrue();
        (item1 == item2).Should().BeTrue();
        (item1 != item2).Should().BeFalse();
    }

    [Fact]
    public void should_return_false_when_compared_to_null()
    {
        var item = new IdEqualityItem { Id = Guid.NewGuid() };

        item.Equals(null).Should().BeFalse();
    }

    [Fact]
    public void should_return_true_when_reference_equal()
    {
        var item = new IdEqualityItem { Id = Guid.NewGuid() };

        item.Equals(item).Should().BeTrue();
    }

    [Fact]
    public void should_return_false_when_different_component_values()
    {
        var item1 = new IdEqualityItem { Id = Guid.NewGuid() };
        var item2 = new IdEqualityItem { Id = Guid.NewGuid() };

        item1.Equals(item2).Should().BeFalse();
    }

    [Fact]
    public void should_handle_null_equality_components()
    {
        var item1 = new CompositeEqualityItem { Name = null, Value = 42 };
        var item2 = new CompositeEqualityItem { Name = null, Value = 42 };

        item1.Equals(item2).Should().BeTrue();
        item1.GetHashCode().Should().Be(item2.GetHashCode());
    }

    [Fact]
    public void should_compute_consistent_hash_code()
    {
        var id = Guid.NewGuid();
        var item1 = new IdEqualityItem { Id = id };
        var item2 = new IdEqualityItem { Id = id };

        item1.GetHashCode().Should().Be(item2.GetHashCode());
    }

    [Fact]
    public void should_compute_different_hash_for_different_values()
    {
        var item1 = new IdEqualityItem { Id = Guid.NewGuid() };
        var item2 = new IdEqualityItem { Id = Guid.NewGuid() };

        item1.GetHashCode().Should().NotBe(item2.GetHashCode());
    }

    [Fact]
    public void should_support_operator_equals()
    {
        var id = Guid.NewGuid();
        var item1 = new IdEqualityItem { Id = id };
        var item2 = new IdEqualityItem { Id = id };

        (item1 == item2).Should().BeTrue();
    }

    [Fact]
    public void should_support_operator_not_equals()
    {
        var item1 = new IdEqualityItem { Id = Guid.NewGuid() };
        var item2 = new IdEqualityItem { Id = Guid.NewGuid() };

        (item1 != item2).Should().BeTrue();
    }

    [Fact]
    public void should_handle_both_null_with_operator()
    {
        IdEqualityItem? left = null;
        IdEqualityItem? right = null;

        (left == right).Should().BeTrue();
        (left != right).Should().BeFalse();
    }

    [Fact]
    public void should_handle_left_null_with_operator()
    {
        IdEqualityItem? left = null;
        var right = new IdEqualityItem { Id = Guid.NewGuid() };

        (left == right).Should().BeFalse();
        (left != right).Should().BeTrue();
    }

    [Fact]
    public void should_handle_right_null_with_operator()
    {
        var left = new IdEqualityItem { Id = Guid.NewGuid() };
        IdEqualityItem? right = null;

        (left == right).Should().BeFalse();
        (left != right).Should().BeTrue();
    }

    [Fact]
    public void should_return_true_with_object_equals_when_equal()
    {
        var id = Guid.NewGuid();
        var item1 = new IdEqualityItem { Id = id };
        object item2 = new IdEqualityItem { Id = id };

        item1.Equals(item2).Should().BeTrue();
    }

    [Fact]
    public void should_return_false_with_object_equals_when_different_type()
    {
        var id = Guid.NewGuid();
        var item1 = new IdEqualityItem { Id = id };
        object item2 = "not an IdEqualityItem";

        item1.Equals(item2).Should().BeFalse();
    }

    [Fact]
    public void should_handle_null_reference_type_id_when_comparing_entities_and_aggregate_roots()
    {
        var leftEntity = new StringIdEntity { Id = null! };
        var rightEntity = new StringIdEntity { Id = null! };
        var populatedEntity = new StringIdEntity("entity-1");

        leftEntity.Equals(rightEntity).Should().BeTrue();
        (leftEntity == rightEntity).Should().BeTrue();
        leftEntity.GetHashCode().Should().Be(rightEntity.GetHashCode());
        leftEntity.Equals(populatedEntity).Should().BeFalse();
        populatedEntity.Equals(leftEntity).Should().BeFalse();

        var leftRoot = new StringIdAggregateRoot { Id = null! };
        var rightRoot = new StringIdAggregateRoot { Id = null! };
        var populatedRoot = new StringIdAggregateRoot("root-1");

        leftRoot.Equals(rightRoot).Should().BeTrue();
        (leftRoot == rightRoot).Should().BeTrue();
        leftRoot.GetHashCode().Should().Be(rightRoot.GetHashCode());
        leftRoot.Equals(populatedRoot).Should().BeFalse();
        populatedRoot.Equals(leftRoot).Should().BeFalse();
    }

    private sealed class StringIdEntity : Entity<string>
    {
        public StringIdEntity() { }

        [SetsRequiredMembers]
        public StringIdEntity(string id)
            : base(id) { }
    }

    private sealed class StringIdAggregateRoot : AggregateRoot<string>
    {
        public StringIdAggregateRoot() { }

        [SetsRequiredMembers]
        public StringIdAggregateRoot(string id)
            : base(id) { }
    }

    [Fact]
    public void should_format_composite_entity_key_invariantly_across_cultures()
    {
        // given - sv-SE uses U+2212 minus and comma decimal separator; de-DE uses comma decimal separator
        IEntity entity = new CompositeKeyEntity(-42, 1.5m, new DateOnly(2024, 5, 6));
        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
            var svKey = entity.GetKey();

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var deKey = entity.GetKey();

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var invariantKey = entity.GetKey();

            svKey.Should().Be(invariantKey);
            deKey.Should().Be(invariantKey);
            invariantKey.Should().Be("-42:1.5:05/06/2024");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private sealed class CompositeKeyEntity(int code, decimal rate, DateOnly effectiveOn) : Entity
    {
        public override IReadOnlyList<object> GetKeys() => [code, rate, effectiveOn];
    }
}
