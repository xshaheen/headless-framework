// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Tests;

public sealed class OperationIdTransformerTests : TestBase
{
    [Theory]
    [InlineData(nameof(OperationIdActions.Upsert), "GET", "ReadUpsert")]
    [InlineData(nameof(OperationIdActions.Upsert), null, "ReadUpsert")]
    [InlineData(nameof(OperationIdActions.Upsert), "POST", "Actions_Upsert")]
    [InlineData(nameof(OperationIdActions.Blank), "GET", "Actions_Blank")]
    [InlineData(nameof(OperationIdActions.Whitespace), "GET", "Actions_Whitespace")]
    public async Task should_name_an_action_after_the_route_name_of_the_attribute_that_serves_the_method(
        string actionName,
        string? httpMethod,
        string expectedId
    )
    {
        var operation = new OpenApiOperation();

        await _TransformAsync(operation, _ActionDescription(actionName, actionName, httpMethod));

        operation.OperationId.Should().Be(expectedId);
    }

    [Fact]
    public async Task should_drop_the_async_suffix_from_an_action_name_that_keeps_it()
    {
        var operation = new OpenApiOperation();

        // MVC keeps the suffix when SuppressAsyncSuffixInActionNames is off.
        await _TransformAsync(operation, _ActionDescription(nameof(OperationIdActions.ListAsync), "ListAsync", "GET"));

        operation.OperationId.Should().Be("Actions_List");
    }

    [Fact]
    public async Task should_name_an_endpoint_after_its_route_name()
    {
        var operation = new OpenApiOperation();

        await _TransformAsync(
            operation,
            TransformerContexts.Description("GET", "orders", new RouteNameMetadata("ListOrders"))
        );

        operation.OperationId.Should().Be("ListOrders");
    }

    [Fact]
    public async Task should_take_an_explicit_operation_id_over_the_id_the_endpoint_name_set()
    {
        // The native generator has already set the endpoint name as the id.
        var operation = new OpenApiOperation { OperationId = "ListOrders" };

        await _TransformAsync(
            operation,
            TransformerContexts.Description(
                "GET",
                "orders",
                new RouteNameMetadata("ListOrders"),
                new OperationIdAttribute("Orders_List")
            )
        );

        operation.OperationId.Should().Be("Orders_List");
    }

    [Fact]
    public async Task should_take_the_innermost_explicit_operation_id()
    {
        var operation = new OpenApiOperation();

        // A route group's convention comes before the endpoint's own in the metadata.
        await _TransformAsync(
            operation,
            TransformerContexts.Description(
                "GET",
                "orders",
                new OperationIdAttribute("Group_Id"),
                new OperationIdAttribute("Orders_List")
            )
        );

        operation.OperationId.Should().Be("Orders_List");
    }

    [Theory]
    [InlineData("POST", "orders/{id}/line-items", "PostOrdersByIdLineItems")]
    [InlineData("DELETE", "orders", "DeleteOrders")]
    [InlineData("GET", "things/{id:guid}", "GetThingsById")]
    [InlineData("GET", "things/{id?}", "GetThingsById")]
    [InlineData("GET", "things/{id:int=5}", "GetThingsById")]
    [InlineData("GET", "files/{**file-path}", "GetFilesByFilePath")]
    [InlineData("GET", "files/{*path}", "GetFilesByPath")]
    [InlineData("GET", "v{version:apiVersion}/things", "GetVThings")]
    [InlineData("GET", "reports/{year}-{month}", "GetReportsByYearByMonth")]
    [InlineData("GET", "orders/{id", "GetOrders")]
    [InlineData(null, null, "Get")]
    public async Task should_name_an_unnamed_endpoint_after_its_method_and_path(
        string? httpMethod,
        string? relativePath,
        string expectedId
    )
    {
        var operation = new OpenApiOperation();

        await _TransformAsync(operation, TransformerContexts.Description(httpMethod, relativePath));

        operation.OperationId.Should().Be(expectedId);
    }

    [Theory]
    [InlineData(nameof(OperationIdHandlers.AcceptInvitation), "AcceptInvitation")]
    [InlineData(nameof(OperationIdHandlers.AcceptInvitationAsync), "AcceptInvitation")]
    [InlineData(nameof(OperationIdHandlers._AcceptInvitation), "AcceptInvitation")]
    public async Task should_name_an_endpoint_after_its_handler_method(string handlerName, string expectedId)
    {
        var operation = new OpenApiOperation();

        await _TransformAsync(
            operation,
            TransformerContexts.Description("POST", "invitations/{id}/accept", _Handler(handlerName))
        );

        operation.OperationId.Should().Be(expectedId);
    }

    [Fact]
    public async Task should_name_an_endpoint_after_its_path_when_its_handler_is_a_lambda()
    {
        var operation = new OpenApiOperation();
        var lambda = () => "accepted";

        await _TransformAsync(
            operation,
            TransformerContexts.Description("POST", "invitations/{id}/accept", lambda.Method)
        );

        operation.OperationId.Should().Be("PostInvitationsByIdAccept");
    }

    [Fact]
    public async Task should_take_an_endpoint_name_over_the_handler_name()
    {
        var operation = new OpenApiOperation();

        await _TransformAsync(
            operation,
            TransformerContexts.Description(
                "POST",
                "invitations/{id}/accept",
                _Handler(nameof(OperationIdHandlers.AcceptInvitation)),
                new RouteNameMetadata("JoinTeam")
            )
        );

        operation.OperationId.Should().Be("JoinTeam");
    }

    [Fact]
    public async Task should_replace_an_empty_operation_id_and_keep_a_set_one()
    {
        var empty = new OpenApiOperation { OperationId = "" };
        var named = new OpenApiOperation { OperationId = "Mine" };

        await _TransformAsync(empty, TransformerContexts.Description("GET", "orders"));
        await _TransformAsync(named, TransformerContexts.Description("GET", "orders"));

        empty.OperationId.Should().Be("GetOrders");
        named.OperationId.Should().Be("Mine");
    }

    private static MethodInfo _Handler(string name) => typeof(OperationIdHandlers).GetMethod(name)!;

    private static ApiDescription _ActionDescription(string methodName, string actionName, string? httpMethod)
    {
        return new ApiDescription
        {
            HttpMethod = httpMethod,
            RelativePath = "actions",
            ActionDescriptor = new ControllerActionDescriptor
            {
                ControllerName = "Actions",
                ActionName = actionName,
                ControllerTypeInfo = typeof(OperationIdActions).GetTypeInfo(),
                MethodInfo = typeof(OperationIdActions).GetMethod(methodName)!,
            },
        };
    }

    private static Task _TransformAsync(OpenApiOperation operation, ApiDescription description) =>
        new OperationIdTransformer().TransformAsync(operation, TransformerContexts.Operation(description), AbortToken);
}

/// <summary>Action methods read for their HTTP method attributes; not a controller, so MVC never maps it.</summary>
public sealed class OperationIdActions
{
    [HttpGet(Name = "ReadUpsert")]
    [HttpPost]
    public void Upsert() { }

    [HttpGet(Name = "")]
    public void Blank() { }

    [HttpGet(Name = " ")]
    public void Whitespace() { }

    [HttpGet]
    public Task ListAsync() => Task.CompletedTask;
}

/// <summary>Minimal API handler methods read for their names.</summary>
public static class OperationIdHandlers
{
    public static void AcceptInvitation() { }

    public static Task AcceptInvitationAsync() => Task.CompletedTask;

    public static void _AcceptInvitation() { }
}
