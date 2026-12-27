// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Storage.Blobs.Models;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Tus;

/// <summary>
/// Configuration for the TUS Azure Blob Storage store.
/// </summary>
/// <remarks>
/// Options are validated at startup via FluentValidation. The store does not create its container:
/// <c>resources provision -k AzureBlob</c> does, as a deploy step.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class TusAzureStoreOptions
{
    /// <summary>
    /// The canonical configuration section path for TUS Azure Blob Storage store options
    /// (<c>Headless:Tus:Azure</c>).
    /// </summary>
    public const string SectionPath = "Headless:Tus:Azure";

    /// <summary>The name of the Azure Blob Storage container to use for storing uploads.</summary>
    public string ContainerName { get; set; } = "tus-uploads";

    /// <summary>
    /// A prefix prepended to every blob name within the container, acting as a virtual folder path.
    /// </summary>
    /// <remarks>Must not be empty or start with <c>'/'</c>. A trailing slash is appended automatically when
    /// building blob names, so <c>"uploads"</c> and <c>"uploads/"</c> are equivalent.</remarks>
    public string BlobPrefix { get; set; } = "uploads/";

    /// <summary>
    /// When <see langword="true"/>, incoming PATCH data is split into chunks no larger than
    /// <see cref="BlobMaxChunkSize"/> before being staged as Azure block blob blocks.
    /// </summary>
    /// <remarks>
    /// Splitting bounds per-request memory at one chunk and keeps individual blocks small. With
    /// splitting disabled, the entire PATCH body is staged as a single block: seekable bodies
    /// stream directly, but non-seekable bodies (the normal ASP.NET Core request body) are fully
    /// buffered in memory first, and a body above Azure's per-block maximum (4,000 MiB on service
    /// version 2019-12-12 and later) fails at staging.
    /// </remarks>
    public bool EnableChunkSplitting { get; set; } = true;

    /// <summary>
    /// Maximum size in bytes of a single Azure block blob block used when chunk splitting is
    /// enabled.
    /// </summary>
    /// <remarks>
    /// Must be between 1 byte and 100 MB (104,857,600 bytes) — a store-imposed cap that bounds
    /// per-request memory, well below Azure's own per-block maximum of 4,000 MiB (service version
    /// 2019-12-12 and later). Defaults to 16 MB: this value is also the per-request buffering
    /// unit for uploads of 100 MB and above (both append paths hold one block in memory at a
    /// time), so the default bounds memory at 16 MB per concurrent large upload while still
    /// allowing 16 MB × 50,000 blocks = ~780 GB per upload. Raise it for higher single-upload
    /// throughput at the cost of proportional memory per concurrent upload.
    /// </remarks>
    public int BlobMaxChunkSize { get; set; } = 16 * 1024 * 1024; // 16MB

    /// <summary>
    /// Default block size in bytes used for medium-sized uploads when chunk splitting is enabled.
    /// </summary>
    /// <remarks>Defaults to 4 MB. The store selects between this value and
    /// <see cref="BlobMaxChunkSize"/> based on total upload size heuristics.</remarks>
    public int BlobDefaultChunkSize { get; set; } = 4 * 1024 * 1024; // 4MB

    /// <summary>
    /// Maximum number of bytes buffered in memory for a single PATCH body when
    /// <see cref="EnableChunkSplitting"/> is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// No-split mode stages the whole PATCH body as one Azure block, buffering a non-seekable body
    /// (the normal ASP.NET Core request body) entirely in memory first. This cap bounds that buffer
    /// and is the <em>only</em> in-flight memory bound for a Creation-Defer-Length upload, whose
    /// declared length is unknown so the too-much-data guard cannot apply. A PATCH body exceeding the
    /// cap is rejected with a <c>TusStoreException</c>. Defaults to 256 MB. Ignored when
    /// <see cref="EnableChunkSplitting"/> is <see langword="true"/> (each block is bounded by
    /// <see cref="BlobMaxChunkSize"/> instead). Raise it for larger single-block uploads at the cost
    /// of proportional memory per concurrent upload, or enable chunk splitting.
    /// </remarks>
    public int MaxNoSplitBufferSize { get; set; } = 256 * 1024 * 1024; // 256MB

    /// <summary>Public access level applied when <c>resources provision</c> creates the container.</summary>
    /// <remarks>Ignored for a container that already exists. Defaults to <c>None</c> (private).</remarks>
    public PublicAccessType ContainerPublicAccessType { get; set; } = PublicAccessType.None;

    /// <summary>
    /// When <see langword="true"/>, the partial uploads that formed a final concatenated upload are
    /// deleted after the final blob is committed.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="false"/> (partials are kept), matching <c>TusDiskStore</c>'s
    /// default. The tus spec allows partials to be reused for multiple final uploads, so only
    /// enable this when clients never reuse partials. The final upload is already durable when the
    /// deletion runs, so a failure is logged and does not fail the request. The final upload keeps a
    /// mark until its partials are gone, and the expired-upload cleanup deletes what a failure or a
    /// stopped process left.
    /// </remarks>
    public bool DeletePartialFilesOnConcat { get; set; }
}

internal sealed class TusAzureStoreOptionsValidator : AbstractValidator<TusAzureStoreOptions>
{
    public TusAzureStoreOptionsValidator()
    {
        RuleFor(x => x.ContainerName).NotEmpty();

        // The store owns every blob under its prefix and purges them; an empty prefix would claim the whole container,
        // and a leading slash is stripped by Azure's default TrimBlobNameSlashes on write while prefix listings keep it.
        RuleFor(x => x.BlobPrefix)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(prefix => prefix is not ['/', ..])
            .WithMessage("BlobPrefix must not start with '/'");

        RuleFor(x => x.BlobMaxChunkSize)
            .InclusiveBetween(1, 100 * 1024 * 1024) // 100MB
            .WithMessage("BlobMaxChunkSize must be between 1 byte and 100MB");

        // BlobDefaultChunkSize feeds _CalculateOptimalChunkSize/_SplitStreamAsync directly; an out-of-range value
        // (<= 0 or > 100MB) either trips the store's 100MB chunk cap or stalls staging, so validate it like the max.
        RuleFor(x => x.BlobDefaultChunkSize)
            .InclusiveBetween(1, 100 * 1024 * 1024) // 100MB
            .WithMessage("BlobDefaultChunkSize must be between 1 byte and 100MB")
            .LessThanOrEqualTo(x => x.BlobMaxChunkSize)
            .WithMessage("BlobDefaultChunkSize must not exceed BlobMaxChunkSize");

        // Bounds the single owned buffer used for no-split staging; a byte[] cannot exceed Array.MaxLength.
        RuleFor(x => x.MaxNoSplitBufferSize)
            .InclusiveBetween(1, Array.MaxLength)
            .WithMessage("MaxNoSplitBufferSize must be between 1 byte and Array.MaxLength (~2 GB)");

        RuleFor(x => x.ContainerPublicAccessType).IsInEnum();
    }
}
