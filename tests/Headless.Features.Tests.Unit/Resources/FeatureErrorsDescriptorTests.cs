// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features.Resources;
using Headless.Testing.Tests;

namespace Tests.Resources;

public sealed class FeatureErrorsDescriptorTests : TestBase
{
    private readonly DefaultFeatureErrorsDescriptor _sut = new();

    [Fact]
    public void should_emit_unified_g_error_codes_from_feature_error_codes()
    {
        _sut.FeatureIsNotDefined("Reports").Code.Should().Be(FeatureErrorCodes.NotDefined);
        _sut.ProviderNotFound("Custom").Code.Should().Be(FeatureErrorCodes.ProviderNotFound);
        _sut.ProviderIsReadonly("Default").Code.Should().Be(FeatureErrorCodes.ProviderReadOnly);
        _sut.ProviderNotAllowed("Reports", "Tenant").Code.Should().Be(FeatureErrorCodes.ProviderNotAllowed);
        _sut.VersionMismatch("Tenant").Code.Should().Be(FeatureErrorCodes.VersionMismatch);
        FeatureMessageDescriber.FeatureCurrentlyUnavailable().Code.Should().Be(FeatureErrorCodes.CurrentlyNotAvailable);
    }

    [Fact]
    public void should_localize_feature_is_not_defined_in_arabic()
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var english = _sut.FeatureIsNotDefined("Reports").Description;

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            var arabic = _sut.FeatureIsNotDefined("Reports").Description;

            english.Should().Be("The feature 'Reports' is undefined.");
            arabic.Should().NotBe(english).And.Contain("Reports");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
