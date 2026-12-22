// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;

namespace Tests.Setup;

public sealed class ServiceDefaultsXmlCommentTests : TestBase
{
    [Fact]
    public void should_not_compile_the_xml_comments_into_the_package()
    {
        // eng/OpenApiXmlComments.targets removes the generator that emits XmlCommentCache; Headless.OpenApi reads the
        // comments at run time.
        typeof(HeadlessServiceDefaultsOptions)
            .Assembly.GetTypes()
            .Should()
            .NotContain(x => x.Name.Contains("XmlCommentCache", StringComparison.Ordinal));
    }
}
