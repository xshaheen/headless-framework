// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// What one project declares, as one registration. Declare a partial class that implements it, such as
/// <c>public sealed partial class OrdersModule : IModule;</c>, and the build writes its <see cref="Register"/> method from
/// the project's role classes, such as its endpoint groups. Add it with <see cref="SetupModules.AddModule{TModule}"/>.
/// </summary>
/// <remarks>
/// A project declares at most one generated module, and a project that declares none registers nothing by generation. The
/// class is top-level, non-generic, non-abstract, and partial, and has no <c>Register</c> method of its own. Make it
/// <see langword="internal"/> when only the project's own setup method adds it. A non-partial type with its own
/// <see cref="Register"/> method is left alone as a hand-written module.
/// </remarks>
public interface IModule
{
    /// <summary>Registers what the project declares. Call <c>AddModule</c> instead, which runs it once.</summary>
    /// <param name="services">The service collection to register in.</param>
    static abstract void Register(IServiceCollection services);
}
