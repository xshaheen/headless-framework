// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs.Internal;

/// <summary>
/// Rejects a host whose request serializer has no metadata for the argument type of a registered job. A trimmed or
/// native AOT app has no reflection fallback, so without this check the gap shows as a failed enqueue or run long after
/// the deploy.
/// </summary>
/// <param name="services">
/// Provider the check resolves from inside <c>ValidateAsync</c>: the catalog and the serializer options are final only
/// after every registration has run.
/// </param>
internal sealed class JobsSerializationStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        var options = services.GetRequiredService<JobsRequestSerializationOptions>().SerializerOptions;

        JobFunctionRegistry registry;

        try
        {
            registry = services.GetRequiredService<JobFunctionRegistry>();
        }
#pragma warning disable ERP022 // Deliberate: the catalog check, the seed check, or the initializer owns this failure
        catch (Exception)
        {
            // A catalog that cannot be built has no argument types to check. Failing here too would report one mistake
            // twice and turn its InvalidOperationException into an aggregate. On a default host with no recurring jobs
            // the initializer is what reports it, so a command that starts no service, such as `check`, does not.
            return Task.CompletedTask;
        }
#pragma warning restore ERP022

        var missing = new List<string>();

        // Scheduling and compensation look jobs up in this index, which also holds a job a module declared with a
        // descriptor alone.
        foreach (
            var (requestType, descriptor) in registry.DescriptorsByRequestType.OrderBy(
                x => x.Value.FunctionName,
                StringComparer.Ordinal
            )
        )
        {
            var functionName = descriptor.FunctionName;

            try
            {
                if (!options.TryGetTypeInfo(requestType, out _))
                {
                    missing.Add($"  - {requestType} (job '{functionName}')");
                }
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
            {
                // TryGetTypeInfo throws for a contract it cannot build, such as two properties with one JSON name. That
                // is one more entry in the report, so it must not hide the types after it.
                missing.Add($"  - {requestType} (job '{functionName}'): {e.Message}");
            }
        }

        if (missing.Count == 0)
        {
            return Task.CompletedTask;
        }

        throw new InvalidOperationException(
            "The job request serializer has no usable JSON metadata for these argument types:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, missing)
                + Environment.NewLine
                + "Declare each missing type on a JsonSerializerContext with [JsonSerializable] and add that context "
                + "through ConfigureRequestJsonOptions. Where an entry carries an error, fix the contract it names."
        );
    }
}
