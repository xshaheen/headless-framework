// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.HtmlRendering;

/// <summary>
/// Configures HTML rendering during <c>AddHeadlessHtmlRendering(setup =&gt; …)</c>. Provider packages contribute a
/// <c>Use…</c> extension such as <c>UseRazor</c> from <c>Headless.HtmlRendering.Razor</c>.
/// </summary>
[PublicAPI]
public sealed class HeadlessHtmlRenderingSetupBuilder
{
    internal HeadlessHtmlRenderingSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal List<IHtmlRenderingProviderOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Queues a provider extension whose services are added after setup gates pass. Called by provider packages'
    /// <c>Use…</c> members rather than by application code.
    /// </summary>
    /// <param name="extension">The provider extension.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> is <see langword="null"/>.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)] // provider-package plumbing, not an application-code API
    public void RegisterExtension(IHtmlRenderingProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }
}
