// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;

namespace Tests.Testcontainers;

public sealed class TestDatabaseOwnerTests : TestBase
{
    [Fact]
    public void should_return_owner_for_base_and_valid_derived_database_names()
    {
        var owner = TestDatabaseOwner.NewId();
        var derived = TestDatabaseOwner.Derived(owner, "extra_1");
        var maxLengthSuffix = new string('a', 63 - owner.Length - 1);
        var maxLengthDerived = TestDatabaseOwner.Derived(owner, maxLengthSuffix);

        TestDatabaseOwner.OwnerOf(owner).Should().Be(owner);
        TestDatabaseOwner.OwnerOf(derived).Should().Be(owner);
        TestDatabaseOwner.OwnerOf(maxLengthDerived).Should().Be(owner);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a]b")]
    [InlineData("UPPER")]
    [InlineData("a-b")]
    [InlineData("a b")]
    public void should_reject_unchecked_database_suffixes_in_owner_of(string invalidSuffix)
    {
        var owner = TestDatabaseOwner.NewId();
        var database = $"{owner}_{invalidSuffix}";

        TestDatabaseOwner.OwnerOf(database).Should().BeNull();
    }

    [Fact]
    public void should_reject_oversized_derived_database_names_in_owner_of()
    {
        var owner = TestDatabaseOwner.NewId();
        var oversized = $"{owner}_{new string('a', 63 - owner.Length)}";

        oversized.Should().HaveLength(64);
        TestDatabaseOwner.OwnerOf(oversized).Should().BeNull();
    }
}
