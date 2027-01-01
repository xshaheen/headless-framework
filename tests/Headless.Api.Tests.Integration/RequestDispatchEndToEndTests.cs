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
/// Drives mediator endpoints through a real host, the real sender, and the Headless exception handler: what binds, what a
/// client receives, and how a returned and a thrown error reach the wire.
/// </summary>
public sealed class RequestDispatchEndToEndTests : TestBase
{
    private readonly WidgetCalls _calls = new();

    [Fact]
    public async Task should_bind_a_get_request_from_the_route_and_query_and_answer_its_value()
    {
        // given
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
        _calls.Count.Should().Be(0);
    }

    [Theory]
    [InlineData("returned")]
    [InlineData("thrown")]
    public async Task should_answer_the_same_problem_for_a_returned_and_a_thrown_error(string id)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync($"/widgets/{id}", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(404);
        problem.RootElement.GetProperty("instance").GetString().Should().Be($"/widgets/{id}");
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
        builder.Services.AddSingleton(_calls);
        builder.Services.AddRequestHandler<FindWidget, Result<WidgetView>, FindWidgetHandler>();
        builder.Services.AddRequestHandler<CreateWidget, Result<WidgetView>, CreateWidgetHandler>();

        var app = builder.Build();

        app.UseExceptionHandler();
        app.MapGet<FindWidget>("/widgets/{id}");
        app.MapPost<CreateWidget>("/widgets");

        await app.StartAsync(AbortToken);

        return app;
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public sealed record WidgetView(string Id, string Name);

    public sealed record FindWidget(string Id, string? Lang) : IRequest<Result<WidgetView>>;

    public sealed record CreateWidget(string Name) : IRequest<Result<WidgetView>>;

    public sealed class WidgetCalls
    {
        public int Count { get; set; }
    }

    public sealed class FindWidgetHandler : IRequestHandler<FindWidget, Result<WidgetView>>
    {
        public ValueTask<Result<WidgetView>> HandleAsync(FindWidget request, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<Result<WidgetView>>(
                request.Id switch
                {
                    "returned" => Error.NotFound("widget:not_found", "The widget does not exist."),
                    "thrown" => throw Error.NotFound("widget:not_found", "The widget does not exist."),
                    _ => new WidgetView(request.Id, request.Lang ?? "none"),
                }
            );
        }
    }

    public sealed class CreateWidgetHandler(WidgetCalls calls) : IRequestHandler<CreateWidget, Result<WidgetView>>
    {
        public ValueTask<Result<WidgetView>> HandleAsync(CreateWidget request, CancellationToken cancellationToken)
        {
            calls.Count++;

            return ValueTask.FromResult<Result<WidgetView>>(new WidgetView("w2", request.Name));
        }
    }
}
