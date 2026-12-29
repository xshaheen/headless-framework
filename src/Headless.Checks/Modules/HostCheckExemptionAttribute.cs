// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>
/// Tells the build of a host that one finding of a host check is deliberate, such as a module that a worker leaves out.
/// Everything else stays checked. The error of the check prints the line to add. The running application never reads it.
/// </summary>
/// <example>
/// <code>
/// [assembly: HostCheckExemption("HA021", typeof(Reports.ReportsModule), "The worker makes no reports.")]
/// </code>
/// </example>
/// <param name="check">The ID of the check, such as <c>HA020</c>.</param>
/// <param name="subject">
/// What the finding is about, as the finding writes it. Use it for what has a name and no type the host can write, such
/// as the identity of a job.
/// </param>
/// <param name="reason">Why the finding is deliberate, for the next reader. The build reports an empty one.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HostCheckExemptionAttribute(string check, string subject, string reason) : Attribute
{
#pragma warning disable CA1019 // The type is stored as its name in Subject, so both constructors fill one property.
    /// <summary>Exempts a type, such as a module or a request.</summary>
    /// <param name="check">The ID of the check, such as <c>HA021</c>.</param>
    /// <param name="subject">The type the finding names.</param>
    /// <param name="reason">Why the finding is deliberate, for the next reader. The build reports an empty one.</param>
    public HostCheckExemptionAttribute(string check, Type subject, string reason)
        : this(check, subject.FullName ?? subject.Name, reason) { }
#pragma warning restore CA1019

    /// <summary>The ID of the check.</summary>
    public string Check { get; } = check;

    /// <summary>What is exempt.</summary>
    public string Subject { get; } = subject;

    /// <summary>Why the finding is deliberate.</summary>
    public string Reason { get; } = reason;
}
