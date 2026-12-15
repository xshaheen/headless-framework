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
        attribute.ControllerType.Should().BeNull();
        attribute.ActionName.Should().BeNull();
    }

    [Fact]
    public void should_store_controller_type_and_action_name_when_declared_by_controller_action()
    {
        var attribute = new EntityTagSourceAttribute(typeof(FakeOrdersController), nameof(FakeOrdersController.Get));

        attribute.OperationId.Should().BeNull();
        attribute.ControllerType.Should().Be<FakeOrdersController>();
        attribute.ActionName.Should().Be(nameof(FakeOrdersController.Get));
    }

    [Fact]
    public void should_store_controller_type_and_action_name_on_generic_attribute()
    {
        var attribute = new EntityTagSourceAttribute<FakeOrdersController>(nameof(FakeOrdersController.Get));
        IEntityTagSourceMetadata metadata = attribute;

        attribute.ControllerType.Should().Be<FakeOrdersController>();
        attribute.ActionName.Should().Be(nameof(FakeOrdersController.Get));
        metadata.OperationId.Should().BeNull();
        metadata.ControllerType.Should().Be<FakeOrdersController>();
        metadata.ActionName.Should().Be(nameof(FakeOrdersController.Get));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_operation_id(string operationId)
    {
        var create = () => new EntityTagSourceAttribute(operationId);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_a_null_controller_type()
    {
        var create = () => new EntityTagSourceAttribute(null!, nameof(FakeOrdersController.Get));

        create.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_action_name(string actionName)
    {
        var nonGeneric = () => new EntityTagSourceAttribute(typeof(FakeOrdersController), actionName);
        var generic = () => new EntityTagSourceAttribute<FakeOrdersController>(actionName);

        nonGeneric.Should().Throw<ArgumentException>();
        generic.Should().Throw<ArgumentException>();
    }

    private sealed class FakeOrdersController
    {
        public void Get() { }
    }
}
