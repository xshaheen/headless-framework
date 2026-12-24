// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Features.Resources;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Setup;

public sealed class FeatureRegistrationTests : TestBase
{
    [Fact]
    public void should_keep_the_apps_error_descriptor_when_it_is_registered_first()
    {
        // given
        var descriptor = Substitute.For<IFeatureErrorsDescriptor>();
        var services = new ServiceCollection();
        services.AddSingleton(descriptor);

        // when
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IFeatureErrorsDescriptor>().Should().BeSameAs(descriptor);
    }

    [Theory]
    [InlineData(typeof(DuplicateFeatureProvider), "*Duplicate feature name: Reports.Export*")]
    [InlineData(typeof(DuplicateGroupProvider), "*existing feature group with name: Reports*")]
    [InlineData(typeof(ValidProvider), null)]
    public async Task should_validate_the_static_catalog_at_startup(Type definitionProvider, string? failure)
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(definitionProvider);
        services.Configure<FeatureManagementProvidersOptions>(options =>
            options.DefinitionProviders.Add(definitionProvider)
        );
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        await using var provider = services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessStartupValidator>()
            .Where(static v => v.GetType().Assembly == typeof(FeatureManagementProvidersOptions).Assembly);

        // when
        var act = async () =>
        {
            foreach (var validator in validators)
            {
                await validator.ValidateAsync(AbortToken);
            }
        };

        // then
        if (failure is null)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(failure);
        }
    }

    private sealed class ValidProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context) =>
            context.AddGroup("Reports").AddChild(new FeatureDefinitionCreateOptions { Name = "Reports.Export" });
    }

    private sealed class DuplicateFeatureProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Reports").AddChild(new FeatureDefinitionCreateOptions { Name = "Reports.Export" });
            context.AddGroup("Billing").AddChild(new FeatureDefinitionCreateOptions { Name = "Reports.Export" });
        }
    }

    private sealed class DuplicateGroupProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Reports");
            context.AddGroup("Reports");
        }
    }

    private sealed class RegistrationTestDbContext(DbContextOptions<RegistrationTestDbContext> options)
        : DbContext(options);
}
