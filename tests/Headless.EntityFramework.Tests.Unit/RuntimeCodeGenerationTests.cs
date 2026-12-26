// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Saving and dispatching domain events must run only code that the build compiled.</summary>
public sealed class RuntimeCodeGenerationTests : TestBase
{
    [Theory]
    [InlineData(typeof(IDomainEventDispatcher), "IServiceProviderIsService.IsService")]
    [InlineData(typeof(HeadlessDbContext), "Expression.Lambda")]
    public void should_compile_no_code_at_run_time(Type typeInAssembly, string knownCall)
    {
        var members = _ReferencedMembers(typeInAssembly.Assembly);

        // A call the assembly does make proves that the scan reads its calls.
        members.Should().Contain(knownCall);
        members
            .Should()
            .NotContain(name =>
                name.EndsWith(".Compile", StringComparison.Ordinal)
                || name.StartsWith("DynamicMethod.", StringComparison.Ordinal)
                || name.StartsWith("AssemblyBuilder.", StringComparison.Ordinal)
            );
    }

    /// <summary>Every member of another assembly that this one calls, as <c>Type.Member</c>.</summary>
    private static List<string> _ReferencedMembers(Assembly assembly)
    {
        using var stream = File.OpenRead(assembly.Location);
        using var file = new PEReader(stream);
        var metadata = file.GetMetadataReader();

        return
        [
            .. metadata
                .MemberReferences.Select(metadata.GetMemberReference)
                .Select(member => $"{_TypeName(metadata, member.Parent)}.{metadata.GetString(member.Name)}"),
        ];
    }

    private static string _TypeName(MetadataReader metadata, EntityHandle parent)
    {
        return parent.Kind is HandleKind.TypeReference
            ? metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)parent).Name)
            : parent.Kind.ToString();
    }
}
