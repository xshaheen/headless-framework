// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;

namespace Tests;

public sealed class IfMatchContextExtensionsTests : TestBase
{
    [Fact]
    public void should_return_the_tag_the_request_supplied()
    {
        var tag = EntityTag.FromUInt32(42);

        new FixedIfMatchContext(tag).GetRequiredEntityTag().Should().Be(tag);
    }

    [Fact]
    public void should_throw_if_match_required_when_the_request_supplied_no_tag()
    {
        var context = new FixedIfMatchContext(entityTag: null);

        var read = () => context.GetRequiredEntityTag();

        read.Should().Throw<IfMatchRequiredException>();
    }

    [Fact]
    public void should_not_report_create_only_for_an_implementation_that_predates_it()
    {
        IIfMatchContext context = new FixedIfMatchContext(entityTag: null);

        context.IsCreateOnly.Should().BeFalse();
    }

    private sealed class FixedIfMatchContext(EntityTag? entityTag) : IIfMatchContext
    {
        public EntityTag? EntityTag { get; } = entityTag;

        public bool HasValue => EntityTag is not null;
    }
}
