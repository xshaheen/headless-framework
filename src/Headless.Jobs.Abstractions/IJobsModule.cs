// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// One project's Jobs registration: its <c>[Job]</c> invokers, argument types, descriptors, and middleware. The
/// <c>AppModule</c> that the build generates for a project with jobs implements it.
/// </summary>
/// <remarks>
/// A host adds the whole project with <c>services.AddModule&lt;MyApp.AppModule&gt;()</c>, before or after
/// <c>AddHeadlessJobs</c>. Nothing registers implicitly: a project whose module is not added contributes no jobs or
/// middleware, even when its assembly is loaded.
/// </remarks>
public interface IJobsModule
{
    /// <summary>
    /// Adds this module's registrations to one host's catalog. The Jobs setup calls it once per host, when the host's
    /// job registry is built, for every added or contributed module; do not call it directly.
    /// </summary>
    /// <param name="catalog">The catalog of the host being built.</param>
    static abstract void Register(JobsCatalogBuilder catalog);
}
