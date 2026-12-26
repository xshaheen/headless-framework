// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What a project states about itself only for the build of its host.</summary>
internal static class HostFactKinds
{
    /// <summary>The project adds the module that is the subject.</summary>
    public const string ModuleAdded = "module-added";

    /// <summary>The project sends the request that is the subject.</summary>
    public const string RequestSent = "request-sent";

    /// <summary>
    /// The project handles the request that is the subject with a class its module does not register. The open
    /// <c>IRequestHandler&lt;,&gt;</c> as the subject means that nobody can tell which requests it handles.
    /// </summary>
    public const string RequestHandled = "request-handled";
}
