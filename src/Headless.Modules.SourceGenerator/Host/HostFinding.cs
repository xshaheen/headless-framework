// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>One thing a check found.</summary>
/// <param name="Subject">What it is about.</param>
/// <param name="Arguments">
/// The arguments of the rule's message. The host step adds one more after them: the line that exempts the subject.
/// </param>
internal sealed record HostFinding(HostSubject Subject, EquatableArray<string> Arguments)
{
    public static HostFinding Create(HostSubject subject, params string[] arguments) =>
        new(subject, new EquatableArray<string>(arguments));
}
