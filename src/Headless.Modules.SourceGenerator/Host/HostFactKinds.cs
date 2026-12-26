// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What a project states about itself only for the build of its host.</summary>
internal static class HostFactKinds
{
    /// <summary>The project adds the module that is the subject.</summary>
    public const string ModuleAdded = "module-added";

    /// <summary>
    /// The module that is the subject has an effect only in a host that references the assembly in <c>Identity</c>, or the
    /// assembly of another such fact. A module with no such fact always has one.
    /// </summary>
    public const string ModuleUsedBy = "module-used-by";

    /// <summary>The project sends the request that is the subject.</summary>
    public const string RequestSent = "request-sent";

    /// <summary>The project handles the request that is the subject with a class its module does not register.</summary>
    public const string RequestHandled = "request-handled";
}
