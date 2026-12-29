// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Api;
using Headless.Testing.Tests;

namespace Tests;

public sealed class GeoCoordinateViewTests : TestBase
{
    [Fact]
    public void should_format_coordinates_with_invariant_culture()
    {
        var originalCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var view = new GeoCoordinateView(30.0444, 31.2357);

            view.ToString().Should().Be("(30.0444, 31.2357)");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
