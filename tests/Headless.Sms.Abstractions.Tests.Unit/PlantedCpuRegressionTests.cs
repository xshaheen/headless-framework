// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;

namespace Tests;

public sealed class PlantedCpuRegressionTests
{
    [Fact]
    public void should_burn_cpu()
    {
        var hash = new byte[32];
        for (var i = 0; i < 60_000_000; i++)
        {
            SHA256.HashData(hash, hash);
        }

        hash.Should().NotBeEmpty();
    }
}
