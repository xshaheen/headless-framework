// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Features.Resources;
using Headless.Testing.Tests;

namespace Tests.Resources;

public sealed class FeatureErrorsDescriptorTests : TestBase
{
    private readonly DefaultFeatureErrorsDescriptor _sut = new();

    [Fact]
    public void should_emit_unified_g_error_codes_from_feature_error_codes()
    {
        _sut.FeatureIsNotDefined("Reports").Code.Should().Be(FeatureErrors.Codes.FeatureNotDefined);
        _sut.ProviderNotFound("Custom").Code.Should().Be(FeatureErrors.Codes.FeatureProviderNotFound);
        _sut.ProviderIsReadonly("Default").Code.Should().Be(FeatureErrors.Codes.FeatureProviderReadonly);
        _sut.ProviderNotAllowed("Reports", "Tenant").Code.Should().Be(FeatureErrors.Codes.FeatureProviderNotAllowed);
        _sut.VersionMismatch("Tenant").Code.Should().Be(FeatureErrors.Codes.FeatureVersionMismatch);
        _sut.VersionMismatch("Tenant").Params!["providerName"].Should().Be("Tenant");
        FeatureErrors
            .FeatureCurrentlyNotAvailable("Single", new[] { "Reports" })
            .Code.Should()
            .Be(FeatureErrors.Codes.FeatureCurrentlyNotAvailable);
    }

    [Fact]
    public void should_localize_feature_is_not_defined_in_arabic()
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var english = _sut.FeatureIsNotDefined("Reports").Message;

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            var arabic = _sut.FeatureIsNotDefined("Reports").Message;

            english.Should().Be("The feature 'Reports' is undefined.");
            arabic.Should().NotBe(english).And.Contain("Reports");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
