// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;

namespace Tests.Linq;

public sealed class QueryableExtensionsTests
{
    private sealed record QueryableTestEntity(int Id, string Name);

    private readonly List<QueryableTestEntity> _queryableTestEntities =
    [
        new(1, "Headless"),
        new(2, "Charities"),
        new(3, "Storm"),
    ];

    [Fact]
    public void should_apply_filter_when_where_if_condition_is_true_with_real_query()
    {
        // given
        var query = _queryableTestEntities.AsQueryable();
        Expression<Func<QueryableTestEntity, bool>> predicate = entity => entity.Name.Contains('a');

        // when
        var result = query.WhereIf(true, predicate);

        // then
        result.Should().HaveCount(2);
        result.Select(e => e.Name).Should().BeEquivalentTo("Headless", "Charities");
    }

    [Fact]
    public void should_select_only_specific_fields_when_where_if_condition_is_true()
    {
        // given
        var query = _queryableTestEntities.AsQueryable();
        Expression<Func<QueryableTestEntity, bool>> predicate = entity => entity.Id > 1;

        // when
        var result = query.WhereIf(true, predicate).Select(e => e.Name).ToList();

        // then
        result.Should().HaveCount(2);
        result.Should().BeEquivalentTo("Charities", "Storm");
    }

    [Fact]
    public void should_not_apply_filter_but_return_sorted_results_when_where_if()
    {
        // given
        var query = _queryableTestEntities.AsQueryable();
        Expression<Func<QueryableTestEntity, bool>> predicate = entity => entity.Id > 1;

        // when
        var result = query.WhereIf(false, predicate).OrderBy(e => e.Name).ToList();

        // then
        result.Should().HaveCount(3);
        result.Select(e => e.Name).Should().BeEquivalentTo("Headless", "Storm", "Charities");
    }

    [Fact]
    public void should_filter_concrete_queryable_subtype_without_invalid_cast_when_condition_is_true()
    {
        // given - mimics DbSet<T> where Queryable.Where returns a different IQueryable<T> implementation
        var query = new ConcreteQueryable<QueryableTestEntity>(_queryableTestEntities.AsQueryable());
        Expression<Func<QueryableTestEntity, bool>> predicate = entity => entity.Id > 1;
        Expression<Func<QueryableTestEntity, int, bool>> indexedPredicate = (entity, index) => index > 0;

        // when
        var filtered = query.WhereIf(true, predicate).ToList();
        var indexedFiltered = query.WhereIf(true, indexedPredicate).ToList();
        var unfiltered = query.WhereIf(false, predicate).ToList();

        // then
        filtered.Select(e => e.Name).Should().Equal("Charities", "Storm");
        indexedFiltered.Select(e => e.Name).Should().Equal("Charities", "Storm");
        unfiltered.Should().HaveCount(3);
    }

    private sealed class ConcreteQueryable<T>(IQueryable<T> inner) : IQueryable<T>
    {
        public Type ElementType => inner.ElementType;
        public Expression Expression => inner.Expression;
        public IQueryProvider Provider => inner.Provider;

        public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
