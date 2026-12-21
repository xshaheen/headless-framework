// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Blobs.FileSystem;

/// <summary>Configuration for the file-system blob storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class FileSystemBlobStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for file-system blob storage options
    /// (<c>Headless:Blobs:FileSystem</c>). Default registrations bind this section; named registrations bind
    /// <c>Headless:Blobs:FileSystem:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Blobs:FileSystem";

    /// <summary>
    /// Absolute path to the root directory under which all containers and blobs are stored. Required.
    /// All blob paths are resolved relative to this directory, and path-traversal attempts that escape it
    /// are rejected with an <see cref="ArgumentException"/>.
    /// </summary>
    public required string BaseDirectoryPath { get; set; }
}

internal sealed class FileSystemBlobStorageOptionsValidator : AbstractValidator<FileSystemBlobStorageOptions>
{
    public FileSystemBlobStorageOptionsValidator()
    {
        RuleFor(x => x.BaseDirectoryPath)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(path => Path.IsPathFullyQualified(path))
            .WithMessage("'{PropertyName}' must be an absolute, fully-qualified path.");
    }
}
