// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// What one project declares, as one registration. The build generates it: a project with at least one role class, such
/// as an endpoint group, gets a <c>&lt;AssemblyName&gt;.AppModule</c>. Add it with
/// <see cref="SetupModules.AddModule{TModule}"/>.
/// </summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IModule
{
    /// <summary>Registers what the project declares. Call <c>AddModule</c> instead, which runs it once.</summary>
    /// <param name="services">The service collection to register in.</param>
    static abstract void Register(IServiceCollection services);
}
