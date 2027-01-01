// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;

namespace Tests.ApiDescription;

public sealed class EntityTagSourceAttributeTests : TestBase
{
    [Fact]
    public void should_store_operation_id_when_declared_by_operation_id()
    {
        var attribute = new EntityTagSourceAttribute("Orders_Get");

        attribute.OperationId.Should().Be("Orders_Get");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_operation_id(string operationId)
    {
        var create = () => new EntityTagSourceAttribute(operationId);

        create.Should().Throw<ArgumentException>();
    }
}
