// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.HtmlRendering;

/// <summary>Defines the setup-time hook through which an HTML rendering provider registers its services.</summary>
/// <remarks>
/// A provider's <c>Use…</c> member registers one instance with
/// <see cref="HeadlessHtmlRenderingSetupBuilder.RegisterExtension"/>; <c>AddHeadlessHtmlRendering</c> invokes
/// <see cref="AddServices"/> once the setup gates pass.
/// </remarks>
[PublicAPI]
public interface IHtmlRenderingProviderOptionsExtension
{
    /// <summary>Registers the provider's <see cref="IHtmlRenderer"/> implementation and options.</summary>
    /// <param name="services">The application service collection.</param>
    void AddServices(IServiceCollection services);
}
