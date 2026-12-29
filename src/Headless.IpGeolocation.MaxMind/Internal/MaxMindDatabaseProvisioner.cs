// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Hosting;
using MaxMind.Db;
using Microsoft.Extensions.Options;

namespace Headless.IpGeolocation.Internal;

/// <summary>
/// Offers the database files as a provisioned resource, so an image build or a deploy step can download them with
/// <c>resources provision -k MaxMind</c> and a new host starts with them on disk.
/// </summary>
internal sealed class MaxMindDatabaseProvisioner(
    MaxMindDatabases databases,
    MaxMindDatabaseSync sync,
    IOptions<MaxMindOptions> options
) : IResourceProvisioner
{
    private readonly MaxMindOptions _options = options.Value;

    public string Kind => SetupMaxMind.DatabasesResourceKind;

    public string Name => "databases";

    // The MaxMindDatabases warm-up already holds readiness until the files are on disk, downloading them when it can,
    // so a second startup check would only repeat it.
    public ResourceStartupCheck StartupCheck => ResourceStartupCheck.None;

    // The files are the only data, so there is nothing to purge apart from deleting them.
    public bool CanPurge => false;

    // Without credentials the files are the application's own to place, so there is nothing to download. An operator
    // runs provision on purpose, so it tries a download that failed recently again instead of waiting out the retry delay.
    public async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        if (!_options.HasCredentials)
        {
            return;
        }

        var failures = await sync.UpdateAllNowAsync(cancellationToken).ConfigureAwait(false);

        if (failures.Count > 0)
        {
            throw MaxMindDatabaseSync.ToException(failures);
        }
    }

    public Task VerifyAsync(CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        var unreadable = new List<string>();
        var ioErrors = new List<(string EditionId, Exception Error)>();

        foreach (var editionId in databases.Editions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = databases.PathOf(editionId);

            if (!File.Exists(path))
            {
                missing.Add(editionId);

                continue;
            }

            try
            {
                databases.Open(path, databases.RoleOf(editionId)).Reader.Dispose();
            }
            catch (InvalidDatabaseException)
            {
                unreadable.Add(editionId);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ioErrors.Add((editionId, e));
            }
        }

        if (missing.Count == 0 && unreadable.Count == 0 && ioErrors.Count == 0)
        {
            return Task.CompletedTask;
        }

        var problems = new List<string>(3);

        if (missing.Count > 0)
        {
            problems.Add($"missing: {string.Join(", ", missing)}");
        }

        if (unreadable.Count > 0)
        {
            problems.Add($"not a readable MaxMind database: {string.Join(", ", unreadable)}");
        }

        if (ioErrors.Count > 0)
        {
            problems.Add(
                $"could not be read: {string.Join(", ", ioErrors.Select(static e => $"{e.EditionId} ({e.Error.Message})"))}"
            );
        }

        var message = $"MaxMind databases {string.Join("; ", problems)}.";

        if (missing.Count > 0 || unreadable.Count > 0)
        {
            var fix = _options.HasCredentials
                ? $"Run 'resources provision -k {SetupMaxMind.DatabasesResourceKind}' to download them."
                : "Place each one in the database directory as <EditionId>.mmdb, or set AccountId and LicenseKey to download them.";
            message = $"{message} {fix}";
        }

        var inner = ioErrors.Count switch
        {
            0 => null,
            1 => ioErrors[0].Error,
            _ => new AggregateException(ioErrors.Select(static e => e.Error)),
        };

        throw inner is null
            ? new ResourceProvisioningException(message)
            : new ResourceProvisioningException(message, inner);
    }

    public Task PurgeAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The MaxMind databases hold no data apart from the files themselves; run 'resources delete' to delete them."
        );

    public Task DeleteAsync(CancellationToken cancellationToken) => sync.DeleteAllAsync(cancellationToken);

    public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<KeyValuePair<string, string>> status =
        [
            .. databases.Editions.Select(editionId => new KeyValuePair<string, string>(
                editionId,
                databases.Get(editionId) is { } database
                    ? "built " + database.BuildDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : "missing"
            )),
            new("downloads", _options.HasCredentials ? "enabled" : "disabled"),
        ];

        return Task.FromResult(status);
    }
}
