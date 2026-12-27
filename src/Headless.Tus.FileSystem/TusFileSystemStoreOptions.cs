// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Tus;

/// <summary>Configuration for the TUS file-system store.</summary>
/// <remarks>
/// Options are validated at startup via FluentValidation. The store does not create its root folder:
/// <c>resources provision -k TusDirectory</c> does, as a deploy step.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class TusFileSystemStoreOptions
{
    /// <summary>
    /// The canonical configuration section path for TUS file-system store options
    /// (<c>Headless:Tus:FileSystem</c>).
    /// </summary>
    public const string SectionPath = "Headless:Tus:FileSystem";

    /// <summary>
    /// The absolute path of the folder the store keeps its uploads in. The store owns everything under it:
    /// <c>resources purge</c> and <c>resources delete</c> remove the folder's whole content.
    /// </summary>
    public string BaseDirectoryPath { get; set; } = "";

    /// <summary>
    /// The free bytes the store keeps on the folder's volume. A creating request that would leave less is refused
    /// with <c>507 Insufficient Storage</c>. <see langword="null"/>, the default, turns the check off.
    /// </summary>
    /// <remarks>
    /// The check counts the bytes every unfinished upload still owes: its declared length minus what it already
    /// wrote, or the endpoint's maximum size while its length is deferred. It is exact within one process and
    /// approximate across processes that share the folder.
    /// </remarks>
    public long? MinimumFreeBytes { get; set; }

    /// <summary>
    /// Creates the root and every tenant folder readable only by the account the host runs as (mode <c>0700</c>).
    /// <see langword="true"/> by default. Ignored on Windows.
    /// </summary>
    public bool RestrictDirectoryAccess { get; set; } = true;

    /// <summary>
    /// How long an upload a crash left half-created (no metadata, or no expiration) is kept before the
    /// expired-uploads cleanup removes it, measured from its last write. Defaults to 24 hours.
    /// </summary>
    public TimeSpan OrphanGracePeriod { get; set; } = TimeSpan.FromHours(24);
}

internal sealed class TusFileSystemStoreOptionsValidator : AbstractValidator<TusFileSystemStoreOptions>
{
    public TusFileSystemStoreOptionsValidator()
    {
        RuleFor(x => x.BaseDirectoryPath)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(Path.IsPathFullyQualified)
            .WithMessage("BaseDirectoryPath must be an absolute, fully-qualified path.");

        RuleFor(x => x.MinimumFreeBytes).GreaterThan(0);
        RuleFor(x => x.OrphanGracePeriod).GreaterThan(TimeSpan.Zero);
    }
}
