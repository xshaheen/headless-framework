// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Controllers;

public sealed class ApiControllerBaseTests : TestBase
{
    [Fact]
    public void should_return_wrapped_collection_envelope_for_locale_values_envelope()
    {
        // given
        EnumLocale<SampleStatus>[] expected =
        [
            new() { Value = SampleStatus.Draft, DisplayName = "Draft" },
            new()
            {
                Value = SampleStatus.Published,
                DisplayName = "Published",
                Description = "Visible to everyone",
            },
        ];
        var accessor = Substitute.For<IEnumLocaleAccessor>();
        accessor.GetLocale<SampleStatus>().Returns(expected);
        var controller = _CreateController(services => services.AddSingleton(accessor));

        // when
        var actionResult = controller.GetStatusOptionsWrapped();

        // then
        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        var envelope = ok.Value.Should().BeOfType<CollectionEnvelope<EnumLocale<SampleStatus>>>().Subject;
        envelope.Items.Should().BeSameAs(expected);
    }

    [Fact]
    public void should_keep_returning_raw_array_for_locale_values()
    {
        // given
        EnumLocale<SampleStatus>[] expected = [new() { Value = SampleStatus.Draft, DisplayName = "Draft" }];
        var accessor = Substitute.For<IEnumLocaleAccessor>();
        accessor.GetLocale<SampleStatus>().Returns(expected);
        var controller = _CreateController(services => services.AddSingleton(accessor));

        // when
        var actionResult = controller.GetStatusOptionsRaw();

        // then
        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        ok.Value.Should().BeSameAs(expected);
    }

    [Fact]
    public void should_throw_when_locale_accessor_is_not_registered()
    {
        // given
        var controller = _CreateController();

        // when
        var action = () => controller.GetStatusOptionsWrapped();

        // then
        action.Should().Throw<InvalidOperationException>().WithMessage("*IEnumLocaleAccessor*");
    }

    [Fact]
    public void should_wrap_collection_without_copying_for_ok_collection()
    {
        // given
        IReadOnlyCollection<string> source = ["one", "two"];
        var controller = _CreateController();

        // when
        var actionResult = controller.WrapItems(source);

        // then
        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        var envelope = ok.Value.Should().BeOfType<CollectionEnvelope<string>>().Subject;
        envelope.Items.Should().BeSameAs(source);
    }

    [Fact]
    public void should_materialize_enumerable_once_for_ok_collection()
    {
        // given
        var enumerations = 0;

        IEnumerable<string> Sequence()
        {
            enumerations++;
            yield return "alpha";
            yield return "beta";
        }

        var controller = _CreateController();

        // when
        var actionResult = controller.WrapItems(Sequence());

        // then
        enumerations.Should().Be(1);
        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        var envelope = ok.Value.Should().BeOfType<CollectionEnvelope<string>>().Subject;
        envelope.Items.Should().Equal("alpha", "beta");
    }

    [Fact]
    public void should_return_empty_envelope_when_ok_collection_receives_null()
    {
        // given
        var controller = _CreateController();

        // when
        var actionResult = controller.WrapItems(null);

        // then
        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        var envelope = ok.Value.Should().BeOfType<CollectionEnvelope<string>>().Subject;
        envelope.Should().BeSameAs(CollectionEnvelope.Empty<string>());
    }

    private static TestApiController _CreateController(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);

        return new TestApiController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() },
            },
        };
    }

    public enum SampleStatus
    {
        Draft,
        Published,
    }

    private sealed class TestApiController : ApiControllerBase
    {
        public ActionResult<CollectionEnvelope<EnumLocale<SampleStatus>>> GetStatusOptionsWrapped() =>
            LocaleValuesEnvelope<SampleStatus>();

        public ActionResult<EnumLocale<SampleStatus>[]> GetStatusOptionsRaw() => LocaleValues<SampleStatus>();

        public ActionResult<CollectionEnvelope<string>> WrapItems(IEnumerable<string>? items) => OkCollection(items);
    }
}
