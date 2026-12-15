// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;

namespace Tests.Http;

public sealed class MappedAcceptLanguageHeaderRequestCultureProviderTests : TestBase
{
    [Fact]
    public async Task should_map_only_matching_candidates_after_the_header_limit_and_quality_sort()
    {
        var provider = new MappedAcceptLanguageHeaderRequestCultureProvider(
            new Dictionary<string, RequestCulture>(StringComparer.Ordinal) { ["ar"] = new("ar-EG", "ar") }
        )
        {
            MaximumAcceptLanguageHeaderValuesToTry = 4,
        };
        var context = new DefaultHttpContext();
        context.Request.Headers.AcceptLanguage = "ar;q=0.4, fr-CA;q=0.8, de;q=0.4, AR-sa;q=0.4, en;q=1";

        var result = await provider.DetermineProviderCultureResult(context);

        result.Should().NotBeNull();
        result.Cultures.Select(tag => tag.ToString()).Should().Equal("fr-CA", "ar-EG", "de", "ar-EG");
        result.UICultures.Select(tag => tag.ToString()).Should().Equal("fr-CA", "ar", "de", "ar");
    }
}
