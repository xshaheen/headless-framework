// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Collections;

namespace Tests.Collections;

public sealed class TypeListTests
{
    private interface IShape;

    private sealed class Rectangle : IShape;

    private sealed class Circle : IShape;

    private readonly TypeList<IShape> _shapeTypeList = [];

    [Fact]
    public void should_add_shape_to_list_when_add()
    {
        // when
        _shapeTypeList.Add<Rectangle>();

        // then
        _shapeTypeList.Should().ContainSingle();
        _shapeTypeList.Contains<Rectangle>().Should().BeTrue();
    }

    [Fact]
    public void should_prevent_duplicate_shapes_when_try_add()
    {
        // when
        var firstAdd = _shapeTypeList.TryAdd<Rectangle>();
        var secondAdd = _shapeTypeList.TryAdd<Rectangle>();

        // then
        firstAdd.Should().BeTrue();
        secondAdd.Should().BeFalse();
        _shapeTypeList.Should().ContainSingle();
    }

    [Fact]
    public void should_throw_exception_for_invalid_type_when_add()
    {
        // when
        var act = () => _shapeTypeList.Add(typeof(string));

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*should be instance of*IShape*");
    }

    [Fact]
    public void should_return_true_for_registered_shape_when_contains()
    {
        // given
        _shapeTypeList.Add<Circle>();

        // when
        var containsCircle = _shapeTypeList.Contains<Circle>();

        // then
        containsCircle.Should().BeTrue();
    }

    [Fact]
    public void should_remove_shape_from_list_when_remove()
    {
        // given
        _shapeTypeList.Add<Rectangle>();

        // when
        _shapeTypeList.Remove<Rectangle>();

        // then
        _shapeTypeList.Contains<Rectangle>().Should().BeFalse();
        _shapeTypeList.Should().BeEmpty();
    }

    [Fact]
    public void should_return_the_type_at_the_index_when_indexer()
    {
        // given
        _shapeTypeList.Add<Rectangle>();
        _shapeTypeList.Add<Circle>();

        // when & then
        _shapeTypeList[1].Should().Be<Circle>();
    }

    [Fact]
    public void should_throw_argument_null_when_type_is_null()
    {
        // given
        _shapeTypeList.Add<Rectangle>();

        // when & then
        FluentActions.Invoking(() => _shapeTypeList.Add(null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => _shapeTypeList.Insert(0, null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => _shapeTypeList[0] = null!).Should().Throw<ArgumentNullException>();
        _shapeTypeList.Should().ContainSingle().Which.Should().Be<Rectangle>();
    }

    [Fact]
    public void should_name_the_array_when_copy_to_receives_null()
    {
        // when
        var act = () => _shapeTypeList.CopyTo(null!, 0);

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("array");
    }
}
