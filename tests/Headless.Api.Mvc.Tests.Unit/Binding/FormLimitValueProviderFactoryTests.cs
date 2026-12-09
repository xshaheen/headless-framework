// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Api.Options;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;

namespace Tests.Binding;

public sealed class FormLimitValueProviderFactoryTests : TestBase
{
    private const string _UrlEncoded = "application/x-www-form-urlencoded";

    [Fact]
    public async Task should_throw_413_bad_request_when_the_form_exceeds_its_limits()
    {
        // given
        var context = _CreateContext(_UrlEncoded, "a=1&b=2&c=3", valueCountLimit: 2);
        var factory = new FormLimitValueProviderFactory();

        // when
        var act = () => factory.CreateValueProviderAsync(context);

        // then
        var thrown = await act.Should().ThrowExactlyAsync<BadHttpRequestException>();
        thrown.Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        thrown.Which.InnerException.Should().BeOfType<InvalidDataException>();
    }

    [Fact]
    public async Task should_read_the_form_once_and_add_no_value_provider_when_the_form_is_within_its_limits()
    {
        // given
        var context = _CreateContext(_UrlEncoded, "a=1&b=2", valueCountLimit: 2);
        var factory = new FormLimitValueProviderFactory();

        // when
        await factory.CreateValueProviderAsync(context);

        // then - MVC's form value provider reads the cached form next
        context.ValueProviders.Should().BeEmpty();
        context.ActionContext.HttpContext.Features.Get<IFormFeature>()!.Form.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_leave_a_malformed_form_to_mvc_form_value_providers()
    {
        // given - multipart without a boundary is malformed, not too large
        var context = _CreateContext("multipart/form-data", "a=1", valueCountLimit: 2);
        var factory = new FormLimitValueProviderFactory();

        // when
        var act = () => factory.CreateValueProviderAsync(context);

        // then
        await act.Should().NotThrowAsync();
        context.ValueProviders.Should().BeEmpty();
    }

    [Theory]
    [InlineData("application/json", true)]
    [InlineData(_UrlEncoded, false)]
    public async Task should_not_read_the_body_when_nothing_would_bind_from_the_form(
        string contentType,
        bool formFactoriesPresent
    )
    {
        // given - a JSON body, or an action whose filters removed the form providers to stream an upload
        var context = _CreateContext(contentType, "a=1&b=2&c=3", valueCountLimit: 2, formFactoriesPresent);
        var factory = new FormLimitValueProviderFactory();

        // when
        await factory.CreateValueProviderAsync(context);

        // then
        context.ActionContext.HttpContext.Request.Body.Position.Should().Be(0);
    }

    [Fact]
    public void should_register_once_ahead_of_mvc_form_value_providers()
    {
        // given
        var options = new MvcOptions();
        options.ValueProviderFactories.Add(new FormValueProviderFactory());
        var configure = new ConfigureMvcApiOptions();

        // when
        configure.Configure(options);
        configure.Configure(options);

        // then
        options.ValueProviderFactories[0].Should().BeOfType<FormLimitValueProviderFactory>();
        options.ValueProviderFactories.OfType<FormLimitValueProviderFactory>().Should().ContainSingle();
    }

    private static ValueProviderFactoryContext _CreateContext(
        string contentType,
        string body,
        int valueCountLimit,
        bool formFactoriesPresent = true
    )
    {
        var httpContext = new DefaultHttpContext
        {
            Request = { ContentType = contentType, Body = new MemoryStream(Encoding.UTF8.GetBytes(body)) },
        };
        httpContext.Features.Set<IFormFeature>(
            new FormFeature(httpContext.Request, new FormOptions { ValueCountLimit = valueCountLimit })
        );

        var controller = new ControllerContext(
            new ActionContext(httpContext, new RouteData(), new ControllerActionDescriptor())
        )
        {
            ValueProviderFactories = formFactoriesPresent
                ? [new FormLimitValueProviderFactory(), new FormValueProviderFactory()]
                : [new FormLimitValueProviderFactory(), new QueryStringValueProviderFactory()],
        };

        return new ValueProviderFactoryContext(controller);
    }
}
