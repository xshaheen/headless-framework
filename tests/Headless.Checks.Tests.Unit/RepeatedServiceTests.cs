// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Tests;

public sealed class RepeatedServiceTests
{
    private readonly A _own = new();

    [Fact]
    public void should_keep_the_last_of_several_entries_that_are_the_object_of_the_container()
    {
        _Repeated(_own, new B(), _own, _own).Should().Equal(true, false, true, false);
    }

    [Fact]
    public void should_keep_an_object_that_somebody_made_in_place_of_the_one_of_the_container()
    {
        _Repeated(new A(), _own).Should().Equal(false, true);
        _Repeated(_own, new A()).Should().Equal(true, false);
    }

    [Fact]
    public void should_keep_every_object_that_somebody_made()
    {
        // One class twice, possibly with different arguments.
        _Repeated(new A(), _own, new A()).Should().Equal(false, true, false);
        _Repeated(new B(), new B()).Should().Equal(false, false);
    }

    [Fact]
    public void should_not_ask_the_container_when_every_class_is_there_once()
    {
        object[] all = [_own, new B()];

        all.IsRepeated(0, new NoProvider()).Should().BeFalse();
    }

    private IEnumerable<bool> _Repeated(params object[] all)
    {
        var services = new Holding(_own);

        return Enumerable.Range(0, all.Length).Select(index => all.IsRepeated(index, services));
    }

    private sealed class A;

    private sealed class B;

    private sealed class Holding(object own) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetType() == serviceType ? own : null;
    }

    private sealed class NoProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException(serviceType.Name);
    }
}
