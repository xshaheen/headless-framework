// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using Headless;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// Drives the plain-value <c>Map*Request</c> routes through a real host and the Headless exception handler: what binds,
/// what a client receives, and how a handler's exception reaches the wire.
/// </summary>
public sealed class PlainRequestDispatchEndToEndTests : TestBase
{
    private readonly ISender _sender = Substitute.For<ISender>();

    [Fact]
    public async Task should_bind_a_get_request_from_the_route_and_query_and_answer_its_value()
    {
        // given
        _sender
            .Send(Arg.Any<FindWidget>(), Arg.Any<CancellationToken>())
            .Returns(call => new WidgetView(call.Arg<FindWidget>().Id, call.Arg<FindWidget>().Lang ?? "none"));
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/widgets/w1?lang=ar", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var widget = await response.Content.ReadFromJsonAsync<WidgetView>(AbortToken);
        widget.Should().Be(new WidgetView("w1", "ar"));
    }

    [Fact]
    public async Task should_bind_a_post_request_from_the_body_and_answer_its_value()
    {
        // given
        _sender
            .Send(Arg.Any<CreateWidget>(), Arg.Any<CancellationToken>())
            .Returns(call => new WidgetView("w2", call.Arg<CreateWidget>().Name));
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.PostAsJsonAsync("/widgets", new CreateWidget("Gear"), AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var widget = await response.Content.ReadFromJsonAsync<WidgetView>(AbortToken);
        widget.Should().Be(new WidgetView("w2", "Gear"));
    }

    [Fact]
    public async Task should_answer_a_400_problem_for_an_empty_body_without_sending()
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = new StringContent("", System.Text.Encoding.UTF8, "application/json");

        // when
        using var response = await client.PostAsync("/widgets", content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_write_a_thrown_exception_as_the_handlers_problem_response()
    {
        // given
        _sender
            .Send(Arg.Any<FindWidget>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<WidgetView>>(_ =>
                throw Error.NotFound("widget:not_found", "The widget does not exist.")
            );
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/widgets/missing", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(404);
        problem.RootElement.GetProperty("instance").GetString().Should().Be("/widgets/missing");
    }

    private async Task<WebApplication> _CreateAppAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddSingleton(_sender);

        var app = builder.Build();

        app.UseExceptionHandler();
        app.MapGetRequest<FindWidget, WidgetView>("/widgets/{id}");
        app.MapPostRequest<CreateWidget, WidgetView>("/widgets");

        await app.StartAsync(AbortToken);

        return app;
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public sealed record WidgetView(string Id, string Name);

    public sealed record FindWidget(string Id, string? Lang) : IRequest<WidgetView>;

    public sealed record CreateWidget(string Name) : IRequest<WidgetView>;
}
