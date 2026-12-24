// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;

namespace Tests.Exceptions;

public sealed class EntityNotFoundExceptionTests
{
    [Fact]
    public void should_set_properties_correctly_when_use_guid_key()
    {
        // given
        const string entity = "QueryableTestEntity";
        var key = Guid.NewGuid();

        // when
        var exception = new EntityNotFoundException(entity, key);

        // then
        exception.Entity.Should().Be(entity);
        exception.Key.Should().Be(key.ToString());
        exception.Message.Should().Be($"Entity not found - [{entity}:{key}]");
    }

    [Fact]
    public void should_set_properties_correctly_when_use_string_key()
    {
        // given
        const string entity = "QueryableTestEntity";
        const string key = "TestKey";

        // when
        var exception = new EntityNotFoundException(entity, key);

        // then
        exception.Entity.Should().Be(entity);
        exception.Key.Should().Be(key);
        exception.Message.Should().Be($"Entity not found - [{entity}:{key}]");
    }

    [Fact]
    public void should_set_properties_correctly_when_use_int_key()
    {
        // given
        const string entity = "QueryableTestEntity";
        const int key = 123;

        // when
        var exception = new EntityNotFoundException(entity, key);

        // then
        exception.Entity.Should().Be(entity);
        exception.Key.Should().Be(key.ToString(CultureInfo.InvariantCulture));
        exception.Message.Should().Be($"Entity not found - [{entity}:{key}]");
    }

    [Fact]
    public void should_set_properties_correctly_when_use_long_key()
    {
        // given
        const string entity = "QueryableTestEntity";
        const long key = 123L;

        // when
        var exception = new EntityNotFoundException(entity, key);

        // then
        exception.Entity.Should().Be(entity);
        exception.Key.Should().Be(key.ToString(CultureInfo.InvariantCulture));
        exception.Message.Should().Be($"Entity not found - [{entity}:{key}]");
    }

    [Fact]
    public void should_set_properties_correctly_when_use_strongly_typed_key()
    {
        // given
        const string entity = "QueryableTestEntity";
        var key = new UserId("user-1");

        // when
        var exception = new EntityNotFoundException(entity, key);

        // then
        exception.Entity.Should().Be(entity);
        exception.Key.Should().Be("user-1");
        exception.Message.Should().Be("Entity not found - [QueryableTestEntity:user-1]");
    }

    [Fact]
    public void should_format_strongly_typed_key_with_invariant_culture()
    {
        // given
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

        try
        {
            // when
            var exception = new EntityNotFoundException("QueryableTestEntity", new MoneyAmount(12.5m));

            // then
            exception.Key.Should().Be("12.5");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void should_throw_argument_null_exception_when_strongly_typed_key_is_null()
    {
        // given
        UserId? key = null;

        // when
        var action = () => new EntityNotFoundException("QueryableTestEntity", key!);

        // then
        action.Should().ThrowExactly<ArgumentNullException>().WithParameterName("key");
    }
}
