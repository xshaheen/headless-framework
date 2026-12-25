// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Testing.Tests;
using Tests.Capabilities;

namespace Tests.Policy;

public sealed class CapabilityProofTests : TestBase
{
    public static TheoryData<Type> FlagOwners =>
        [
            typeof(TransportCapabilities),
            typeof(ConsumerClientCapabilities),
            typeof(DataStorageCapabilities),
            typeof(TransportProviderConformanceDriver),
        ];

    [Theory]
    [MemberData(nameof(FlagOwners))]
    public void should_name_one_test_for_every_capability_flag(Type owner)
    {
        var flags = owner
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.PropertyType == typeof(bool))
            .Select(property => property.Name);

        CapabilityProofs
            .All.Where(proof => proof.Owner == owner)
            .Select(proof => proof.Flag)
            .Should()
            .BeEquivalentTo(flags, "a flag that no test stands on lets a provider claim what nobody checks");
    }

    [Fact]
    public void should_name_only_tests_that_run_or_assertions_a_provider_test_calls()
    {
        CapabilityProofs
            .All.Should()
            .AllSatisfy(proof =>
            {
                var methods = proof
                    .Suite.GetMethods()
                    .Where(method => string.Equals(method.Name, proof.Test, StringComparison.Ordinal))
                    .ToList();

                methods.Should().NotBeEmpty();
                methods
                    .Should()
                    .OnlyContain(method => method.IsStatic || Attribute.IsDefined(method, typeof(FactAttribute), true));
            });
    }
}
