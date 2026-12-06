// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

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
    public void should_reject_null_arguments()
    {
        var inner = new ProbeEndpointConventionBuilder();

        var nullBuilderMetadata = () =>
            EndpointConventionBuilderFilteringExtensions.WhereMetadata<MarkerAttribute>(null!);
        var nullBuilderPredicate = () =>
            EndpointConventionBuilderFilteringExtensions.WhereEndpoint(null!, static _ => true);
        var nullPredicate = () => inner.WhereEndpoint(null!);
        var nullAdd = () => inner.WhereMetadata<MarkerAttribute>().Add(null!);
        var nullFinally = () => inner.WhereMetadata<MarkerAttribute>().Finally(null!);

        nullBuilderMetadata.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullBuilderPredicate.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        nullPredicate.Should().Throw<ArgumentNullException>().WithParameterName("predicate");
        nullAdd.Should().Throw<ArgumentNullException>().WithParameterName("convention");
        nullFinally.Should().Throw<ArgumentNullException>().WithParameterName("finallyConvention");
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class MarkerAttribute : Attribute;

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
