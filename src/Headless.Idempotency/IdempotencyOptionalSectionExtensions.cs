// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Idempotency;

/// <summary>
/// Internal plumbing shared by Idempotency modules whose parameterless registration supports bare containers without
/// <see cref="IConfiguration"/> while still binding and tracking reload tokens when configuration is registered.
/// </summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public static class IdempotencyOptionalSectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TOptions"/> with <typeparamref name="TValidator"/>, binds
    /// <paramref name="sectionPath"/> whenever <see cref="IConfiguration"/> is available in DI, tracks the section
    /// path for key-aware validation messages, and wires a change-token source so reloadable providers propagate
    /// updates when configuration is registered.
    /// </summary>
    public static IServiceCollection BindOptionalIdempotencySection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator
    >(this IServiceCollection services, string sectionPath)
        where TOptions : class
        where TValidator : class, IValidator<TOptions>
    {
        Argument.IsNotNull(services);
        Argument.IsNotNullOrWhiteSpace(sectionPath);

        services
            .AddOptions<TOptions, TValidator>()
            .Configure<IServiceProvider>(
                (options, provider) => provider.GetService<IConfiguration>()?.GetSection(sectionPath).Bind(options)
            );
        services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(
            provider => new OptionalConfigurationChangeTokenSource<TOptions>(provider, sectionPath)
        );
        services.TrackOptionsConfigurationSection<TOptions>(sectionPath);

        return services;
    }

    private sealed class OptionalConfigurationChangeTokenSource<TOptions>(IServiceProvider provider, string sectionPath)
        : IOptionsChangeTokenSource<TOptions>
    {
        public string? Name => Options.DefaultName;

        public IChangeToken GetChangeToken() =>
            provider.GetService<IConfiguration>()?.GetSection(sectionPath).GetReloadToken()
            ?? NeverChangeToken.Instance;
    }

    private sealed class NeverChangeToken : IChangeToken
    {
        public static NeverChangeToken Instance { get; } = new();

        public bool HasChanged => false;

        public bool ActiveChangeCallbacks => false;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => NoopDisposable.Instance;

        private sealed class NoopDisposable : IDisposable
        {
            public static NoopDisposable Instance { get; } = new();

            public void Dispose() { }
        }
    }
}
