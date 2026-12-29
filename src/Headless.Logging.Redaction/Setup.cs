// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Hosting;
using Headless.Logging.Internal;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Headless.Logging;

/// <summary>
/// Registers the redactors for the <see cref="HeadlessDataClassifications"/> taxonomy, and the processors that apply
/// them to OpenTelemetry spans.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupLoggingRedaction
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Microsoft's redaction for the Headless taxonomy and applies it to every log entry, whichever logging
        /// stack owns the <see cref="ILoggerFactory"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="SecretDataAttribute"/> values are always erased. <see cref="PrivateDataAttribute"/> and
        /// <see cref="IdentifierDataAttribute"/> values, and any classification without a redactor of its own, are
        /// erased too, unless <see cref="HeadlessRedactionSetupBuilder.UseHmac(IConfigurationSection)"/> pseudonymizes them.
        /// Erasing keeps the property and its name in the log with an empty value.
        /// </para>
        /// <para>
        /// The registered logger factory is wrapped, so a classified <c>[LoggerMessage]</c> parameter is redacted under
        /// any factory, a logged object's classified members are redacted, credential paths an
        /// <see cref="ILogPathRedactor"/> recognizes and query values are replaced in ASP.NET Core's request scope and
        /// request lines, and text patterns from
        /// <see cref="HeadlessRedactionSetupBuilder.MaskText(string, string, Action{LogTextRedactionScope})"/> are
        /// masked, in a logged exception's messages too. A logger factory registered later replaces the wrapped one:
        /// call this method again after it. The host logs a warning at startup when the factory in charge is not
        /// wrapped.
        /// </para>
        /// <para>
        /// Every name classified with <see cref="HeadlessRedactionSetupBuilder.ClassifyProperty"/> is also dropped from
        /// the baggage the runtime propagator injects into outgoing <c>HttpClient</c> calls, process-wide and from this
        /// call on: a handler built earlier keeps the unfiltered propagator.
        /// </para>
        /// <para>
        /// Safe to call from an app and from libraries, in any order: each call adds only what its own
        /// <paramref name="setup"/> asks for, and a factory is never wrapped twice.
        /// </para>
        /// </remarks>
        /// <param name="setup">Adds an HMAC key, text patterns, or mappings of your own.</param>
        /// <returns>The same <see cref="IServiceCollection"/> instance.</returns>
        public IServiceCollection AddHeadlessRedaction(Action<HeadlessRedactionSetupBuilder>? setup = null)
        {
            Argument.IsNotNull(services);

            var builder = new HeadlessRedactionSetupBuilder(services);
            setup?.Invoke(builder);

            services.AddRedaction(redaction =>
            {
                // Only the secret mapping is applied on every call. Private data and identifiers stay with the fallback
                // (erasing) until a UseHmac maps them, so a library's bare call never undoes an app's key.
                redaction.SetRedactor<ErasingRedactor>(new DataClassificationSet(HeadlessDataClassifications.Secret));

                foreach (var action in builder.RedactionActions)
                {
                    action(redaction);
                }
            });

            // One map of classified property names per container, shared by the logger factory, enrichers, span tags,
            // and baggage, so a name is redacted the same way on every channel.
            services.TryAddSingleton(static provider => new LogPropertyRedactors(
                LogPropertyClassification.Resolve(provider, provider.GetService<IRedactorProvider>())
            ));

            RedactingLoggerFactoryRegistration.Register(services);

            services.AddStartupValidator<LogRedactionStartupValidator>();

            // Baggage leaves the process through static propagators, and an HttpClient handler copies the runtime one
            // when it is built, so the classified names join the process-wide filter now, before any host starts.
            ClassifiedBaggageKeys.Add(
                services
                    .Where(static d => d.ServiceType == typeof(LogPropertyClassification) && !d.IsKeyedService)
                    .Select(static d => d.ImplementationInstance)
                    .OfType<LogPropertyClassification>()
                    .Select(static c => c.Name)
            );
            services.AddStartupValidator<PropagatorStartupValidator>();

            // One masker for every channel outside the logger factory, built from the same redactors the logs use.
            services.TryAddSingleton(static provider => new LogTextMasker([
                .. LogTextRedactorRegistration.All(provider).Select(static registration => registration.Redactor),
            ]));

            // Features that cannot reference this package reach the same masker through the Hosting contract.
            services.TryAddSingleton<ILogTextMasker>(static provider => provider.GetRequiredService<LogTextMasker>());

            return services;
        }
    }

    extension(TracerProviderBuilder builder)
    {
        /// <summary>
        /// Adds a processor that replaces every path an <see cref="ILogPathRedactor"/> recognizes in the path tags
        /// (<c>url.path</c>, <c>http.target</c>, <c>url.full</c>) of every span, server and client, when it ends. The
        /// query and fragment of a matching value are dropped. Every value in a <c>url.query</c> tag becomes
        /// <c>Redacted</c>, whatever the path.
        /// </summary>
        /// <remarks>
        /// Processors run in the order they are added, so add this one before any exporter: an exporter added first
        /// exports the span before the path is replaced.
        /// </remarks>
        /// <returns>The same <see cref="TracerProviderBuilder"/> instance.</returns>
        public TracerProviderBuilder AddHeadlessLogPathRedaction()
        {
            Argument.IsNotNull(builder);

            return builder.AddProcessor(static provider => new LogPathRedactionActivityProcessor([
                .. provider.GetServices<ILogPathRedactor>(),
            ]));
        }

        /// <summary>
        /// Adds a processor that redacts every span when it ends: each tag whose name is classified with
        /// <c>ClassifyProperty</c>, and the text of strings and <c>char[]</c> buffers (alone or inside a collection or
        /// dictionary), collections with a custom <see cref="object.ToString"/>, and the status description through the
        /// app's text redactors.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The names and redactors are the ones <c>AddHeadlessRedaction(setup =&gt; setup.ClassifyProperty(…).MaskText(…))</c>
        /// registers; without them the processor does nothing. Every text redactor applies, whatever its log scope. A
        /// classified name is redacted whatever its value's type; a text pattern applies to strings, <c>char[]</c>
        /// buffers, collections with a custom <see cref="object.ToString"/>, and strings inside collections or
        /// dictionaries, leaving numeric tags typed.
        /// </para>
        /// <para>
        /// <c>AddHeadless</c> adds this processor to the tracer it configures. A tracer you build yourself, such as a
        /// worker's, needs this call in its own <c>WithTracing</c>. Building the tracer also makes OpenTelemetry's
        /// default propagator drop classified baggage keys from outgoing calls and messages; a propagator assigned with
        /// <c>Sdk.SetDefaultTextMapPropagator</c> after that is not filtered, and the host warns on its next start.
        /// </para>
        /// <para>
        /// An exception event (<c>Activity.AddException</c>, or an instrumentation's <c>RecordException</c> option)
        /// cannot be rewritten once recorded, so record events from <see cref="LogTextMasker.Mask(Exception)"/> instead:
        /// <c>AddHeadless</c> does that for the ASP.NET Core request span. Processors run in the order they are added,
        /// so add this one before any exporter.
        /// </para>
        /// </remarks>
        /// <returns>The same <see cref="TracerProviderBuilder"/> instance.</returns>
        public TracerProviderBuilder AddHeadlessTextRedaction()
        {
            Argument.IsNotNull(builder);

            return builder.AddProcessor(static provider =>
            {
                // The SDK's static constructor assigns the default propagator; running it first keeps it from replacing
                // the baggage filter on a later first use.
                RuntimeHelpers.RunClassConstructor(typeof(Sdk).TypeHandle);
                ClassifiedBaggageKeys.InstallTextMap(Sdk.SetDefaultTextMapPropagator);

                return new TextRedactionActivityProcessor(
                    provider.GetService<LogTextMasker>(),
                    provider.GetService<LogPropertyRedactors>() ?? LogPropertyRedactors.Empty
                );
            });
        }
    }
}
