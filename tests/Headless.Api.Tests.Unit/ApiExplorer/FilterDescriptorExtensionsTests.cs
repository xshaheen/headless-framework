// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Tests.ApiExplorer;

public sealed class FilterDescriptorExtensionsTests : TestBase
{
    [Fact]
    public void should_return_empty_when_allow_anonymous_filter_precedes_an_authorize_filter()
    {
        var policy = new AuthorizationPolicy([new DenyAnonymousAuthorizationRequirement()], []);
        var descriptors = new List<FilterDescriptor>
        {
            new(new AllowAnonymousFilter(), FilterScope.Controller),
            new(new AuthorizeFilter(policy), FilterScope.Action),
        };

        var requirements = descriptors.GetPolicyRequirements();

        requirements.Should().BeEmpty();
    }

    [Fact]
    public void should_return_empty_when_a_custom_iallow_anonymous_filter_is_present()
    {
        var policy = new AuthorizationPolicy([new DenyAnonymousAuthorizationRequirement()], []);
        var descriptors = new List<FilterDescriptor>
        {
            new(new AuthorizeFilter(policy), FilterScope.Controller),
            new(new CustomAllowAnonymousFilter(), FilterScope.Action),
        };

        var requirements = descriptors.GetPolicyRequirements();

        requirements.Should().BeEmpty();
    }

    [Fact]
    public void should_collect_requirements_from_all_authorize_filters_when_no_allow_anonymous_filter_is_present()
    {
        var requirement1 = new DenyAnonymousAuthorizationRequirement();
        var requirement2 = new RolesAuthorizationRequirement(["Admin"]);
        var descriptors = new List<FilterDescriptor>
        {
            new(new AuthorizeFilter(new AuthorizationPolicy([requirement1], [])), FilterScope.Controller),
            new(new AuthorizeFilter(new AuthorizationPolicy([requirement2], [])), FilterScope.Action),
        };

        var requirements = descriptors.GetPolicyRequirements();

        requirements.Should().HaveCount(2);
        requirements.Should().Contain(requirement1);
        requirements.Should().Contain(requirement2);
    }

    private sealed class CustomAllowAnonymousFilter : IAllowAnonymousFilter;
}
