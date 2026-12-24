// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.AspNetCore.Tests.TestHost;

/// <summary>A request type from another project than the endpoint that binds it, with a default binding never applies.</summary>
internal sealed record TestHostPage
{
    public int Size { get; init; } = 10;
}
