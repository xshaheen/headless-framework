// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Tests.Extensions;

public sealed class RouteBuilderExtensionsTests : TestBase
{
    [Fact]
    public async Task should_map_get_locale_values_wrapped_in_collection_envelope()
    {
        // given
        var currentLocale = Substitute.For<ICurrentLocale>();
        currentLocale.Locale.Returns("ar");
        currentLocale.Language.Returns("ar");
        await using var services = MinimalApiTestHost.CreateServices(s =>
        {
            s.AddSingleton(currentLocale);
            s.AddSingleton<IEnumLocaleAccessor, DefaultEnumLocaleAccessor>();
        });
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        endpoints.MapGetLocaleValues<OrderState>("/options/order-states");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        httpContext.Response.Headers.Vary.ToString().Should().Contain(HeaderNames.AcceptLanguage);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Object);
        var items = body.GetProperty("items");
        items.GetArrayLength().Should().Be(2);
        items[0].GetProperty("displayName").GetString().Should().Be("مسودة");
        items[1].GetProperty("displayName").GetString().Should().Be("مؤكد");
        items[1].GetProperty("description").GetString().Should().Be("تم تأكيد الطلب");
    }

    [Fact]
    public async Task should_publish_collection_envelope_openapi_metadata_for_locale_values()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        endpoints.MapGetLocaleValues<OrderState>("/options/order-states");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);

        // then
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal(HttpMethods.Get);
        var response = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Subject;
        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.Type.Should().Be<CollectionEnvelope<EnumLocale<OrderState>>>();
    }

    [Fact]
    public async Task should_reject_null_arguments_for_map_get_locale_values()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        var nullBuilder = () => ((IEndpointRouteBuilder)null!).MapGetLocaleValues<OrderState>("/options/order-states");
        var nullPattern = () => endpoints.MapGetLocaleValues<OrderState>(null!);

        // then
        nullBuilder.Should().Throw<ArgumentNullException>();
        nullPattern.Should().Throw<ArgumentNullException>();
    }

    public enum OrderState
    {
        [Locale("ar", "مسودة")]
        [Locale("en", "Draft")]
        Draft,

        [Locale("ar", "مؤكد", "تم تأكيد الطلب")]
        [Locale("en", "Confirmed", "Order confirmed")]
        Confirmed,
    }
}
