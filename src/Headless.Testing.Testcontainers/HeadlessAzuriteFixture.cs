// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Testcontainers.Azurite;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// Azurite (Azure Storage emulator) container fixture pinned to <see cref="TestImages.Azurite"/>.
/// Subclass to expose connection helpers, pre-create containers, or opt into cross-process container sharing.
/// </summary>
/// <remarks>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private container.
/// Override <see cref="ShareContainer"/> to return <see langword="true"/> when every blob container, queue, and table
/// created by the suite is isolated under a unique prefix such as <see cref="KeyPrefix"/>; when
/// <see cref="SharedTestContainers.IsEnabled"/> is also <see langword="true"/>, concurrent runs share one long-lived
/// Azurite container per image under a process lease and leave it running on dispose.
/// </remarks>
public class HeadlessAzuriteFixture : IAsyncLifetime
{
    private AzuriteContainer? _container;
    private bool _shared;

    // An account only this container serves, beside the well-known one clients use: Azurite refuses an unsigned request
    // to an account it knows and reports any other missing, so another Azurite on the same host port shows as foreign.
    private string _identityAccount = $"probe{Guid.NewGuid():N}"[..24];

    /// <summary>Creates the fixture.</summary>
    public HeadlessAzuriteFixture()
    {
        PortCheck = _CreatePortCheck(_identityAccount);
    }

    /// <summary>
    /// Gets whether this fixture may attach to the shared Azurite container when
    /// <see cref="SharedTestContainers.IsEnabled"/> is <see langword="true"/>. Defaults to <see langword="false"/>.
    /// Override to return <see langword="true"/> only when the suite isolates every container, queue, and table under
    /// a per-run prefix such as <see cref="KeyPrefix"/>.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.Azurite"/> unless overridden. Override it to run another
    /// version or a variant of the same server.
    /// </summary>
    protected virtual string Image => TestImages.Azurite;

    /// <summary>
    /// Gets a unique per-fixture prefix (<c>t-</c> plus 10 lowercase hex digits) valid for Azure blob container, queue,
    /// and <c>Headless:Prefix</c> naming, so fixtures sharing one Azurite container stay isolated.
    /// </summary>
    public string KeyPrefix { get; } = SharedTestContainers.NewIsolationPrefix();

    /// <summary>
    /// Gets the check that proves the blob, queue, and table ports reach this container. Start a private container that
    /// a test stopped through its <see cref="PublishedPortCheck.StartAsync"/>, so a restart that lands on another host
    /// listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; private set; }

    /// <summary>Gets the started container, for its connection string or mapped ports.</summary>
    public AzuriteContainer Container =>
        _container ?? throw new InvalidOperationException("The Azurite fixture has not been initialized.");

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared server keeps one configuration for every run.
    /// </summary>
    protected virtual AzuriteBuilder Configure()
    {
        return _CreateBaseBuilder(Image, _identityAccount);
    }

    /// <summary>
    /// Starts or attaches to the Azurite container and verifies that its published ports reach this container.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A fixture that shares its container also overrides <see cref="Configure"/>.
    /// </exception>
    protected virtual async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        _shared = SharedTestContainers.IsEnabled && ShareContainer;

        if (ShareContainer)
        {
            SharedTestContainers.ThrowIfSharedOverridesMethod(
                this,
                typeof(HeadlessAzuriteFixture),
                nameof(Configure),
                Type.EmptyTypes,
                "Azurite server"
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("azurite", image, string.Empty) : null;

        if (sharedName is not null)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sharedName));
            _identityAccount = $"probe{Convert.ToHexStringLower(hash, 0, 8)}";
            PortCheck = _CreatePortCheck(_identityAccount);
        }

        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, sharedName),
                (container, ct) => PortCheck.VerifyAsync(container, allowRestart: !_shared, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    ValueTask IAsyncLifetime.InitializeAsync()
    {
        return InitializeAsync();
    }

    /// <summary>Disposes the fixture through <see cref="DisposeAsyncCore"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Removes the container unless it is shared.</summary>
    /// <remarks>A shared container is left running for the next fixture; disposing it would stop it under every other run.</remarks>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        var container = Interlocked.Exchange(ref _container, value: null);

        if (container is not null && !_shared)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private AzuriteContainer _Build(string image, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<AzuriteBuilder, AzuriteContainer>(
                _CreateBaseBuilder(image, _identityAccount),
                sharedName
            )
            : Configure();

        return builder.Build();
    }

    private static AzuriteBuilder _CreateBaseBuilder(string image, string identityAccount)
    {
        return new AzuriteBuilder(image).WithEnvironment(
            "AZURITE_ACCOUNTS",
            $"{AzuriteBuilder.AccountName}:{AzuriteBuilder.AccountKey};{identityAccount}:{AzuriteBuilder.AccountKey}"
        );
    }

    private static PublishedPortCheck _CreatePortCheck(string identityAccount)
    {
        return new(
            [AzuriteBuilder.BlobPort, AzuriteBuilder.QueuePort, AzuriteBuilder.TablePort],
            PublishedPortProbes.AzuriteAccount(identityAccount, AzuriteBuilder.TablePort)
        );
    }
}
