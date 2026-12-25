// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;
using k8s;

namespace Headless.Dashboard.K8s;

/// <summary>
/// Configuration for Kubernetes-based node discovery used by the Messaging Dashboard.
/// Controls which Kubernetes services are listed as peer nodes and how the Kubernetes
/// client connects to the cluster.
/// </summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(K8sClientConfig)])]
public sealed class K8sDiscoveryOptions
{
    /// <summary>The canonical configuration section path for Kubernetes discovery options (<c>Headless:Dashboard:K8s</c>).</summary>
    public const string SectionPath = "Headless:Dashboard:K8s";

    /// <summary>
    /// Kubernetes client configuration used to connect to the cluster API.
    /// Defaults to the ambient in-cluster or kubeconfig-file configuration
    /// resolved by <c>KubernetesClientConfiguration.BuildDefaultConfig()</c>.
    /// </summary>
    /// <remarks>
    /// The ambient configuration is resolved on first read, so assigning an explicit configuration never touches
    /// the host's kubeconfig file, which throws when it is present but incomplete.
    /// </remarks>
    public KubernetesClientConfiguration K8sClientConfig
    {
        get => field ??= KubernetesClientConfiguration.BuildDefaultConfig();
        set;
    }

    /// <summary>
    /// If this is set to TRUE will make all nodes hidden by default. Only kubernetes services
    /// with label "headless.messaging.visibility:show" will be listed in the nodes section.
    /// </summary>
    public bool ShowOnlyExplicitVisibleNodes { get; set; } = true;

    /// <summary>
    /// URL scheme (<c>http</c> or <c>https</c>) of the address the dashboard calls each discovered service at.
    /// Default: <c>http</c>.
    /// </summary>
    /// <remarks>
    /// Dashboard forwarding refuses an <c>http</c> node unless its <c>AllowInsecurePeers</c> is set, so a deployment
    /// that forwards serves the dashboard over HTTPS inside the cluster and sets <c>https</c> here.
    /// </remarks>
    public string Scheme { get; set; } = "http";
}
