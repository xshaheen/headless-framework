// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Blobs;

internal static class ContainerNameValidation
{
    /// <summary>
    /// Accepts <see langword="null"/>, and otherwise a name the provider's normalizer resolves to a container.
    /// </summary>
    public static IRuleBuilderOptions<T, string?> MustBeValidOptionalContainerName<T>(
        this IRuleBuilder<T, string?> ruleBuilder,
        IBlobNamingNormalizer normalizer
    )
    {
        return ruleBuilder
            .Must(name => name is null || _IsValid(name, normalizer))
            .WithMessage("'{PropertyName}' must be a valid container name.");
    }

    private static bool _IsValid(string containerName, IBlobNamingNormalizer normalizer)
    {
        if (string.IsNullOrWhiteSpace(containerName))
        {
            return false;
        }

        try
        {
            _ = BlobLocationResolver.ResolveContainer(containerName, normalizer);

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
