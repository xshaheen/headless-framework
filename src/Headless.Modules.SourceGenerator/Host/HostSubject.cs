// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What a finding is about: the part of it that an exemption names.</summary>
/// <param name="Name">The full name of a type, or the name of something that is not a type.</param>
/// <param name="IsType">Whether the host can write <see langword="typeof"/> of it.</param>
internal readonly record struct HostSubject(string Name, bool IsType)
{
    public static HostSubject Of(HostType type) => new(type.Name, IsType: type.Assembly is null);

    public static HostSubject Of(string name) => new(name, IsType: false);

    /// <summary>The line that exempts this subject from <paramref name="check"/>.</summary>
    public string ExemptionFrom(string check)
    {
        var subject = IsType ? $"typeof({Name})" : HandlerSource.Literal(Name);

        return $"[assembly: Headless.Hosting.HostCheckExemption(\"{check}\", {subject}, \"why this is deliberate\")]";
    }
}
