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

        var missing = services
            .GetRequiredService<JobFunctionRegistry>()
            .RequestTypes.Where(entry => !options.TryGetTypeInfo(entry.Value.Item2, out _))
            .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
            .Select(static entry => $"  - {entry.Value.Item2} (job '{entry.Key}')")
            .ToArray();

        if (missing.Length == 0)
        {
            return Task.CompletedTask;
        }

        throw new InvalidOperationException(
            "The job request serializer has no JSON metadata for these argument types:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, missing)
                + Environment.NewLine
                + "Declare each on a JsonSerializerContext with [JsonSerializable] and add that context through "
                + "ConfigureRequestJsonOptions."
        );
    }
}
