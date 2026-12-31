// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Tests;

public sealed class EndpointConventionBuilderFilteringExtensionsTests : TestBase
{
    [Fact]
    public void should_apply_add_and_finally_conventions_only_to_endpoints_with_matching_metadata()
    {
        var inner = new ProbeEndpointConventionBuilder();

        inner.WhereMetadata<MarkerAttribute>().WithMetadata(new AppliedTag("add"));
        inner.WhereMetadata<MarkerAttribute>().Finally(e => e.Metadata.Add(new AppliedTag("finally")));

        var matching = new ProbeEndpointBuilder();
        matching.Metadata.Add(new MarkerAttribute());
        var nonMatching = new ProbeEndpointBuilder();

        inner.RunOn(matching);
        inner.RunOn(nonMatching);

        matching.Metadata.OfType<AppliedTag>().Select(static t => t.Name).Should().Equal("add", "finally");
        nonMatching.Metadata.OfType<AppliedTag>().Should().BeEmpty();
    }

    [Fact]
    public void should_apply_conventions_only_when_predicate_matches()
    {
        var inner = new ProbeEndpointConventionBuilder();

        inner
            .WhereEndpoint(static e => string.Equals(e.DisplayName, "target", StringComparison.Ordinal))
            .WithMetadata(new AppliedTag("matched"));

        var target = new ProbeEndpointBuilder { DisplayName = "target" };
        var other = new ProbeEndpointBuilder { DisplayName = "other" };

        inner.RunOn(target);
        inner.RunOn(other);

        target.Metadata.OfType<AppliedTag>().Should().ContainSingle().Which.Name.Should().Be("matched");
        other.Metadata.OfType<AppliedTag>().Should().BeEmpty();
    }

    [Fact]
    public void should_apply_conventions_only_when_metadata_predicate_matches()
    {
        var inner = new ProbeEndpointConventionBuilder();

        inner
            .WhereMetadata<TaggedAttribute>(static tag => string.Equals(tag.Scope, "billing", StringComparison.Ordinal))
            .WithMetadata(new AppliedTag("billing-only"));

        var billing = new ProbeEndpointBuilder();
        billing.Metadata.Add(new TaggedAttribute("billing"));
        var catalog = new ProbeEndpointBuilder();
        catalog.Metadata.Add(new TaggedAttribute("catalog"));
        var untagged = new ProbeEndpointBuilder();

        inner.RunOn(billing);
        inner.RunOn(catalog);
        inner.RunOn(untagged);

        billing.Metadata.OfType<AppliedTag>().Should().ContainSingle().Which.Name.Should().Be("billing-only");
        catalog.Metadata.OfType<AppliedTag>().Should().BeEmpty();
        untagged.Metadata.OfType<AppliedTag>().Should().BeEmpty();
    }

    [Fact]
    public void should_exclude_endpoints_carrying_metadata_with_without_metadata()
    {
        var inner = new ProbeEndpointConventionBuilder();

        inner.WithoutMetadata<MarkerAttribute>().WithMetadata(new AppliedTag("included"));

        var excluded = new ProbeEndpointBuilder();
        excluded.Metadata.Add(new MarkerAttribute());
        var included = new ProbeEndpointBuilder();

        inner.RunOn(excluded);
        inner.RunOn(included);

        excluded.Metadata.OfType<AppliedTag>().Should().BeEmpty();
        included.Metadata.OfType<AppliedTag>().Should().ContainSingle().Which.Name.Should().Be("included");
    }

    [Fact]
    public void should_run_finally_convention_when_without_metadata_add_convention_adds_the_excluded_metadata()
    {
        var inner = new ProbeEndpointConventionBuilder();
        var filtered = inner.WithoutMetadata<MarkerAttribute>();

        filtered.Add(static e => e.Metadata.Add(new MarkerAttribute()));
        filtered.Finally(static e => e.Metadata.Add(new AppliedTag("finally")));

        var excluded = new ProbeEndpointBuilder();
        excluded.Metadata.Add(new MarkerAttribute());
        var included = new ProbeEndpointBuilder();

        inner.RunOn(excluded);
        inner.RunOn(included);

        excluded.Metadata.OfType<AppliedTag>().Should().BeEmpty();
        included.Metadata.OfType<MarkerAttribute>().Should().ContainSingle();
        included.Metadata.OfType<AppliedTag>().Should().ContainSingle().Which.Name.Should().Be("finally");
    }

    [Fact]
    public void should_keep_finally_chain_eligibility_when_first_finally_adds_excluded_metadata()
    {
        var inner = new ProbeEndpointConventionBuilder();
        var filtered = inner.WithoutMetadata<MarkerAttribute>();

        filtered.Finally(static e => e.Metadata.Add(new MarkerAttribute()));
        filtered.Finally(static e => e.Metadata.Add(new AppliedTag("second-finally")));

        var excluded = new ProbeEndpointBuilder();
        excluded.Metadata.Add(new MarkerAttribute());
        var included = new ProbeEndpointBuilder();

        inner.RunOn(excluded);
        inner.RunOn(included);

        excluded.Metadata.OfType<AppliedTag>().Should().BeEmpty();
        included.Metadata.OfType<AppliedTag>().Should().ContainSingle().Which.Name.Should().Be("second-finally");
    }

    [Fact]
    public async Task should_filter_a_route_group_by_the_attributes_of_its_handlers()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        var group = app.MapGroup("/orders");
        group.WhereMetadata<MarkerAttribute>().WithMetadata(new AppliedTag("marked"));
        group.WithoutMetadata<MarkerAttribute>().WithMetadata(new AppliedTag("unmarked"));
        group.WhereMetadata<TaggedAttribute>(static x => x.Scope is "billing").WithMetadata(new AppliedTag("billing"));
        group.MapGroup("/inner").MapGet("/marked", [Marker] () => "ok").WithDisplayName("marked");
        group.MapGet("/plain", () => "ok").WithDisplayName("plain");
        group.MapGet("/billing", [Tagged("billing")] () => "ok").WithDisplayName("billing");
        group.MapGet("/catalog", [Tagged("catalog")] () => "ok").WithDisplayName("catalog");

        var tags = ((IEndpointRouteBuilder)app)
            .DataSources.SelectMany(static x => x.Endpoints)
            .ToDictionary(
                static x => x.DisplayName!,
                static x => x.Metadata.OfType<AppliedTag>().Select(static t => t.Name).ToArray(),
                StringComparer.Ordinal
            );

        tags["marked"].Should().Equal("marked");
        tags["plain"].Should().Equal("unmarked");
        tags["billing"].Should().Equal("unmarked", "billing");
        tags["catalog"].Should().Equal("unmarked");
    }

    [Fact]
    public async Task should_run_an_endpoint_filter_only_on_the_handlers_that_carry_the_attribute()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        var group = app.MapGroup("/orders");
        group
            .WhereMetadata<MarkerAttribute>()
            .AddEndpointFilter(
                static (_, _) => ValueTask.FromResult<object?>(TypedResults.StatusCode(StatusCodes.Status418ImATeapot))
            );
        group.MapGet("/marked", [Marker] () => "ok").WithDisplayName("marked");
        group.MapGet("/plain", () => "ok").WithDisplayName("plain");

        var statuses = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(static x => x.Endpoints))
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            await endpoint.RequestDelegate!(context);
            statuses[endpoint.DisplayName!] = context.Response.StatusCode;
        }

        statuses["marked"].Should().Be(StatusCodes.Status418ImATeapot);
        statuses["plain"].Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        var inner = new ProbeEndpointConventionBuilder();

        var nullBuilderMetadata = () =>
            EndpointConventionBuilderFilteringExtensions.WhereMetadata<MarkerAttribute>(null!);
        var nullBuilderMetadataPredicate = () =>
            EndpointConventionBuilderFilteringExtensions.WhereMetadata<TaggedAttribute>(null!, static _ => true);
        var nullMetadataPredicate = () => inner.WhereMetadata<TaggedAttribute>(null!);
        var nullBuilderWithoutMetadata = () =>
            EndpointConventionBuilderFilteringExtensions.WithoutMetadata<MarkerAttribute>(null!);
        var nullBuilderPredicate = () =>
            EndpointConventionBuilderFilteringExtensions.WhereEndpoint(null!, static _ => true);
        var nullPredicate = () => inner.WhereEndpoint(null!);
        var nullAdd = () => inner.WhereMetadata<MarkerAttribute>().Add(null!);
        var nullFinally = () => inner.WhereMetadata<MarkerAttribute>().Finally(null!);

        nullBuilderMetadata.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullBuilderMetadataPredicate.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullMetadataPredicate.Should().Throw<ArgumentNullException>().WithParameterName("predicate");
        nullBuilderWithoutMetadata.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullBuilderPredicate.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullPredicate.Should().Throw<ArgumentNullException>().WithParameterName("predicate");
        nullAdd.Should().Throw<ArgumentNullException>().WithParameterName("convention");
        nullFinally.Should().Throw<ArgumentNullException>().WithParameterName("finallyConvention");
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class MarkerAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class TaggedAttribute(string scope) : Attribute
    {
        public string Scope { get; } = scope;
    }

    private sealed record AppliedTag(string Name);

    private sealed class ProbeEndpointBuilder : EndpointBuilder
    {
        public override Endpoint Build() => new(RequestDelegate, new EndpointMetadataCollection(Metadata), DisplayName);
    }

    private sealed class ProbeEndpointConventionBuilder : IEndpointConventionBuilder
    {
        private readonly List<Action<EndpointBuilder>> _conventions = [];
        private readonly List<Action<EndpointBuilder>> _finallyConventions = [];

        public void Add(Action<EndpointBuilder> convention) => _conventions.Add(convention);

        public void Finally(Action<EndpointBuilder> finallyConvention) => _finallyConventions.Add(finallyConvention);

        public void RunOn(EndpointBuilder builder)
        {
            foreach (var convention in _conventions)
            {
                convention(builder);
            }

            foreach (var finallyConvention in _finallyConventions)
            {
                finallyConvention(builder);
            }
        }
    }
}
