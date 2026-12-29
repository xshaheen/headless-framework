// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Reflection;
using Headless.Testing.Tests;

namespace Tests.Reflections;

public sealed class AssemblyInformationTests : TestBase
{
    [Theory]
    [InlineData("1.2.3+abc1234", "abc1234")]
    [InlineData("1.2.3-rc.1+abc1234", "abc1234")]
    [InlineData("1.2.3+meta+abc1234", "abc1234")]
    [InlineData("1.2.3", null)]
    [InlineData("1.2.3-rc.1", null)]
    [InlineData("1.2.3+", null)]
    [InlineData("1.2.3+   ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void should_extract_commit_number_only_when_build_metadata_follows_plus(
        string? informationalVersion,
        string? expectedCommitNumber
    )
    {
        // given
        var assembly = new FakeMetadataAssembly(informationalVersion);

        // when
        var info = new AssemblyInformation(assembly);

        // then
        info.CommitNumber.Should().Be(expectedCommitNumber);
    }

    private sealed class FakeMetadataAssembly(string? informationalVersion) : Assembly
    {
        public override object[] GetCustomAttributes(Type attributeType, bool inherit)
        {
            if (attributeType == typeof(AssemblyInformationalVersionAttribute) && informationalVersion is not null)
            {
                Attribute[] attrs = [new AssemblyInformationalVersionAttribute(informationalVersion)];
                return attrs;
            }

            Attribute[] empty = [];
            return empty;
        }

        public override object[] GetCustomAttributes(bool inherit)
        {
            Attribute[] attrs = informationalVersion is not null
                ? [new AssemblyInformationalVersionAttribute(informationalVersion)]
                : [];
            return attrs;
        }
    }
}
