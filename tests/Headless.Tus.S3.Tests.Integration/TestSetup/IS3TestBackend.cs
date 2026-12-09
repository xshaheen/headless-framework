// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.TestSetup;

/// <summary>An S3 endpoint the provider-level suites (capability probes, bucket provisioning) run against.</summary>
public interface IS3TestBackend
{
    /// <summary>Creates a client with its own request gate. The caller owns and disposes it.</summary>
    S3TestClient CreateClient();

    /// <summary>
    /// The bucket the suites write to. An emulator shares the fixed <see cref="TusS3StoreFactory.Bucket" />; a real
    /// account gives each run its own, which it drops afterwards.
    /// </summary>
    string Bucket => TusS3StoreFactory.Bucket;

    /// <summary>
    /// Ensures <see cref="Bucket" /> exists when the provider treats bucket creation as out-of-band (such as
    /// Cloudflare R2). Emulators leave bucket creation to <c>TusS3BucketProvisioner</c>.
    /// </summary>
    Task EnsureBucketExistsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
