// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public sealed class PlantedMemoryRegressionTests
{
    [Fact]
    public void should_hold_memory()
    {
        var blocks = new List<byte[]>();
        for (var i = 0; i < 400; i++)
        {
            var block = new byte[1024 * 1024];
            Array.Fill(block, (byte)1);
            blocks.Add(block);
        }

        var sum = 0L;
        for (var pass = 0; pass < 4; pass++)
        {
            foreach (var block in blocks)
            {
                foreach (var value in block)
                {
                    sum += value;
                }
            }
        }

        sum.Should().BePositive();
    }
}
